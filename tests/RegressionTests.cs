using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using BepInEx.Configuration;
using HarmonyLib;
using HarmonyLib.Public.Patching;

// Runs production methods through reflection to avoid adding a test API to the mod.
// Unity objects are never constructed, rendered, or passed to native engine methods.
// Adapter fixtures exercise state/replay, not external producer discovery or Unity CSV execution.
internal static class RegressionTests
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic |
                                     BindingFlags.Static | BindingFlags.Instance;
    private static Assembly product;
    private static string scratch;
    private static int failures, cases;

    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, request) =>
        {
            string name = new AssemblyName(request.Name).Name;
            foreach (string directory in new[] { args[1], args[2] })
            {
                string path = Path.Combine(directory, name + ".dll");
                if (File.Exists(path)) return Assembly.LoadFrom(path);
            }
            return null;
        };
        product = Assembly.LoadFrom(args[0]);
        scratch = args[3];
        InitializePaths();
        Run("automatic saves and repeated cleanup", AutomaticSaves);
        Run("explicit save remains immediate", ExplicitSave);
        Run("stale save completion preserves newer writes", StaleSaveCompletion);
        Run("skipped original preserves pending writes", SkippedSaveCompletion);
        Run("off starts no timing sessions", () => WithProfiling("Off", () =>
        {
            Check(!(bool)T("LoadTimeProfilerPatcher").GetProperty("DetailedProfilingEnabled", Any).GetValue(null) &&
                  !(bool)Call("TimelineProfiler", "BeginConnection", "disabled", true) && Token() == 0,
                "Off allowed a timing session.");
        }));
        Run("basic reports keep failure details and skip callback timing", () =>
            WithProfiling("Basic", () => SummaryReport(false)));
        Run("standard reports keep callbacks and skip extra diagnostics", () =>
            WithProfiling("Standard", () => SummaryReport(true)));
        Run("standard timing precision and rankings", () => HeaderAndRanking(false));
        Run("unrelated lifecycle exit preserves deep scope", UnrelatedLifecycle);
        Run("nested deep scope preserves outer callback", NestedDeepScope);
        Run("recursive deep scope preserves outer callback", () => AssertNestedScope(DeepTarget));
        Run("mismatched tracked exit still clears corrupt scope", MismatchedDeepScope);
        Run("direct entry, duplicate entry, failure and retry", EntryBoundaries);
        WithProfiling("Detailed", () =>
        {
            Run("plugin Start instrumentation is installed once", StartInstrumentation);
            Run("ServerSync receive, nested work, exceptions and reconnect", ConnectionSync);
            Run("detailed precision, rankings and latest totals", () => HeaderAndRanking(true));
            Run("tabular reports and stale work", WorkReports);
            Run("temporary PatchAll timing preserves other owners", PatchAllTiming);
        });
        Run("loading type index respects Harmony fallback, late loads and teardown", TypeLookupTests.Run);
        Run("class patches, immediate calls, state and unpatch", BatchTiming);
        Run("first build deferral, inline guard and superseding failures", FirstBuild);
        Run("menu config writes, reload and exception boundaries", MenuBindTests.Run);
        Run("local spawn changes only the guarded logout wait and preserves other owners", LocalSpawnRules);
        Run("local terrain preserves distance order and rejects unfamiliar game code", LocalTerrainRules);
        Run("single log retention leaves old sidecars untouched", Retention);
        Run("disk log backup skips missing, empty, disabled and append-only logs", BackupDiskSettings);
        Run("disk log backup keeps 20 complete copies in the BepInEx root and preserves other logs", BackupRetention);
        Run("plugin initialization counts postfix and finalizer only once", InitializationOnce);
        Run("LocalizeKey exact supported identities", SupportedIdentities);
        Run("LocalizeKey replay, language isolation and invalidation", LocalizeKeyReplay);
        Run("LocalizeKey stale capture and alias bypass", LocalizeKeyMutation);
        Run("registered plugin GUIDs yield only overlapping features before Awake", PluginConflicts);
        Run("StartupAccelerator detection leaves other experiments enabled", PatcherConflict);
        // A standalone -AssemblyPath can point outside bin/Debug or bin/Release.
        bool debug = args.Length < 5 || args[4] == "Auto"
            ? product.GetCustomAttribute<System.Diagnostics.DebuggableAttribute>()?.IsJITOptimizerDisabled == true
            : args[4].Equals("Debug", StringComparison.OrdinalIgnoreCase);
        if (!debug)
        {
            Run("release omits test entry points and session state", () =>
            {
                foreach (var type in new[] { T("LoadTimeProfilerPatcher"), T("ProfilerLog") })
                    foreach (var member in type.GetMembers(Any))
                        Check(member.Name.IndexOf("Vtm", StringComparison.OrdinalIgnoreCase) < 0,
                            "Test member in release: " + member.Name);
            });
        }
        else
        {
            Run("VTM requires isolated runtime, saves and cache", VtmPaths);
            Run("VTM Profile and Fast keep independent role and reporting policies", VtmPolicies);
            Run("VTM explicit profiling and acceleration combinations on both roles", VtmPresets);
        }
        System.Console.WriteLine(failures == 0 ? "All " + cases + " regression cases passed." : failures + " regression case(s) failed.");
        System.Console.WriteLine("Unity CSV/native lifecycle and multiplayer behavior require in-game validation.");
        return failures == 0 ? 0 : 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InitializePaths()
    {
        // Resolving registered plugins for callback timing initializes BepInEx's own config.
        string root = Path.Combine(scratch, "BepInEx");
        string config = Directory.CreateDirectory(Path.Combine(root, "config")).FullName;
        typeof(BepInEx.Paths).GetProperty("ConfigPath", Any).SetValue(null, config);
        typeof(BepInEx.Paths).GetProperty("BepInExRootPath", Any).SetValue(null, root);
        typeof(BepInEx.Paths).GetProperty("BepInExConfigPath", Any).SetValue(null, Path.Combine(config, "BepInEx.cfg"));
    }

    private static void Run(string name, Action test)
    {
        cases++;
        try { test(); System.Console.WriteLine("PASS " + name); }
        catch (Exception ex)
        {
            failures++;
            System.Console.WriteLine("FAIL " + name + ": " + ex.GetBaseException());
        }
    }

    private static void VtmPaths()
    {
        const string patcher = "LoadTimeProfilerPatcher";
        string gt = Path.Combine(scratch, "GameTest");
        foreach (string role in new[] { "Client", "Server" })
        {
            var root = Path.Combine(gt, "runtime", role);
            var args = new[] { "-vtm", "run-A_1", "-savedir", Path.Combine(gt, "saves", "run-A_1", role) };
            bool Accept(string[] argv) => (bool)Call(patcher, "IsVtmRun", root, argv, role == "Server");
            Check(Accept(args), "Isolated " + role + " was declined.");
            Check(!Accept(args.Concat(args).ToArray()), "Duplicate command line markers accepted.");
            Check(!Accept(args.Take(3).ToArray()), "Missing save path accepted.");
            Check(!(bool)Call(patcher, "IsVtmRun", root, args, role != "Server"), "Inconsistent role accepted.");
            Check(!(bool)Call(patcher, "IsVtmRun", scratch, args, role == "Server"), "Unrelated game root accepted.");
            args[3] = scratch;
            Check(!Accept(args), "Ordinary save directory accepted.");
            args[1] = "..";
            args[3] = Path.Combine(gt, "saves", "..", role);
            Check(!Accept(args), "Traversal in test id accepted.");
        }
        string client = Path.Combine(gt, "runtime", "Client");
        string cache = Path.Combine(gt, "load-cache", "Client");
        Check((string)Call(patcher, "TerrainRoot", client, cache) == cache, "VTM cache rejected.");
        Check(Call(patcher, "TerrainRoot", client, null) == null, "Missing cache root selected storage.");
        try
        {
            Call(patcher, "TerrainRoot", client, scratch);
            throw new InvalidOperationException("Unrelated cache accepted.");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { }
    }

    private static void VtmPolicies()
    {
        const string patcher = "LoadTimeProfilerPatcher";
        bool Flag(string name) => (bool)T(patcher).GetProperty(name, Any).GetValue(null);
        bool Ready() => (bool)Call(patcher, "VtmReportReady");
        string Report() => (string)Call(patcher, "VtmReportPath");
        void CheckCommon() => Check(!Flag("TimeoutProtectionEnabled") && !Flag("ConfigAutoReloadEnabled") &&
            !Flag("LocalizationCacheEnabled") && !Flag("ConfigWriteCoalescingEnabled") &&
            !Flag("DetailedProfilingEnabled") && !Flag("LocalSpawnAccelerationEnabled") && !Flag("HarmonyBatchingEnabled"),
            "Unexpected VTM behavior change.");
        foreach (bool server in new[] { false, true })
        {
            Feature("IsDedicatedServer", server);
            Set("RuntimeEntrypoint", "<ChainloaderCompleted>k__BackingField", true);
            var root = Path.Combine(scratch, "GameTest", "runtime", server ? "Server" : "Client");
            var cache = Path.Combine(scratch, "GameTest", "load-cache", "Client");
            Call(patcher, "ConfigureVtm", "Profile", null, null, root, scratch);
            CheckCommon();
            Check(Flag("ProfilingEnabled") && !Flag("ObjectNameCacheEnabled") && !Flag("LocalTerrainAccelerationEnabled"),
                "Profile either missing or optimizing.");
            Call("ProfilerLog", "Initialize");
            try
            {
                Call(patcher, "BeginVtmWorld");
                int generation = ActiveConnection();
                Call(patcher, "BeginVtmWorld");
                Check((generation != 0) != server && generation == ActiveConnection(),
                    "Direct scene entry lost or duplicated the client timing boundary.");
                Check(Field("TypeLookupCache", "_scope") == null, "Profile started a world index.");
                if (!server) Call("TimelineProfiler", "CancelConnection", "fixture");
                Check(!Ready(), "Cancelled connection marked ready.");
                object startup = Enum.Parse(T("ProfileSession"), "Startup");
                object connection = Enum.Parse(T("ProfileSession"), "Connection");
                var target = server ? startup : connection;
                Call("ProfilerLog", "UpdateTotal", server ? connection : startup, 1, "42.23 s", true);
                Call("ProfilerLog", "UpdateTotal", target, 1, "failed", false);
                Check(!Ready() && Report() == "", "Reported before the correct stage completed.");
                Call("ProfilerLog", "UpdateTotal", target, generation + 2, "2.00 s", true);
                using var reader = new StreamReader(File.Open(Report(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                Check(Ready() && reader.ReadToEnd().Contains("2.00 s"), "Completed report unreadable.");
            }
            finally { Call("ProfilerLog", "DisposeWriter"); }
            Call(patcher, "ConfigureVtm", "Fast", null, null, root, null);
            CheckCommon();
            Check(!Ready() && !Flag("ProfilingEnabled") && Flag("ObjectNameCacheEnabled") &&
                  !Flag("LocalTerrainAccelerationEnabled"), "Fast started unintended features.");
            Call(patcher, "ConfigureVtm", "Fast", null, null, root, cache);
            Check(Flag("LocalTerrainAccelerationEnabled") != server, "Terrain acceleration role mismatch.");
        }
    }

    private static void VtmPresets()
    {
        const string patcher = "LoadTimeProfilerPatcher";
        bool Flag(string name) => (bool)T(patcher).GetProperty(name, Any).GetValue(null);
        string Report() => (string)Call(patcher, "VtmReportPath");
        string cache = Path.Combine(scratch, "GameTest", "load-cache", "Client");
        foreach (bool server in new[] { false, true })
        foreach (bool fast in new[] { false, true })
        foreach (string profile in new[] { "Off", "Standard", "Full" })
        {
            bool full = profile == "Full";
            bool measure = profile != "Off";
            Feature("IsDedicatedServer", server);
            string root = Path.Combine(scratch, "GameTest", "runtime", server ? "Server" : "Client");
            Call(patcher, "ConfigureVtm", fast || !measure ? "Fast" : "Profile", fast ? "Fast" : "Off",
                profile, root, cache);
            Check(Flag("VtmProfile") == measure && Flag("ProfilingEnabled") == measure &&
                  Flag("DetailedProfilingEnabled") == full, "Mismatched measurement " + profile);
            Check(Flag("AccelerationAllowed") == fast && Flag("ObjectNameCacheEnabled") == fast &&
                  Flag("LocalTerrainAccelerationEnabled") == (fast && !server) &&
                  !Flag("HarmonyBatchingEnabled") && !Flag("LocalSpawnAccelerationEnabled"),
                "Wrong acceleration scope for " + profile);
            if (!measure)
            {
                Check(Report() == "", "Measurement Off exposed an old report.");
                if (!fast) Call(patcher, "BeginVtmWorld");
                continue;
            }

            Call("ProfilerLog", "Initialize");
            try
            {
                object target = Enum.Parse(T("ProfileSession"), server ? "Startup" : "Connection");
                if (full)
                {
                    Call("Observation", "Begin", target, 1, 0d);
                    Check((bool)Call("WorkTiming", "Record", Token(), "fixture", "vtm-work", 2d, "ok"),
                        "Full did not collect work.");
                }
                Call("ProfilerLog", "UpdateTotal", target, 1, "1.00 s", true);
                if (full)
                {
                    Check(Report() == "", "Full was ready before the observation finished.");
                    Call("Observation", "Shutdown");
                }
                using var reader = new StreamReader(File.Open(Report(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                string text = reader.ReadToEnd();
                Check(text.Contains("1.00 s") && text.Contains("Build: Detailed") == full &&
                      text.Contains("vtm-work") == full, "Wrong VTM report contents for " + profile);
            }
            finally
            {
                Call("Observation", "Shutdown");
                Call("ProfilerLog", "DisposeWriter");
            }
        }
    }

    private static void LocalSpawnRules()
    {
        const string name = "LocalSpawn";
        var scopeType = T(name).GetNestedType("Scope", Any);
        var scope = Activator.CreateInstance(scopeType, true);
        var target = (MethodInfo)scopeType.GetField("Target", Any).GetValue(scope);
        var original = PatchProcessor.GetOriginalInstructions(target);
        var guards = Enumerable.Range(0, 4).Select(i => new PatchInfo()).ToArray();
        var hook = new HarmonyMethod(M(T(name), "Rewrite"));
        guards[0].transpilers = new[] { new Patch(hook, 0, "sighsorry.LoadTimeProfiler.local-spawn") };
        scopeType.GetField("Guards", Any).SetValue(scope, guards);
        Set(name, "_scope", scope);
        try
        {
            List<CodeInstruction> Rewrite(List<CodeInstruction> code) =>
                ((IEnumerable<CodeInstruction>)Call(name, "Rewrite", code)).ToList();
            var result = Rewrite(original);
            Check(result.Count == original.Count + 6 && result.Count(c => c.Calls(M(T(name), "Duration"))) == 1 &&
                  result.Skip(33).SequenceEqual(original.Skip(27)), "Bed or readiness branches changed");
            var changed = original.ToList();
            changed[30] = new CodeInstruction(OpCodes.Nop);
            Check(Rewrite(changed).SequenceEqual(changed), "Unexpected area check was accelerated");
            guards[1].postfixes = new[] { new Patch(hook, 0, "foreign") };
            Check(Rewrite(original).SequenceEqual(original), "Foreign terrain probe was invoked early");
            var zone = new PatchInfo();
            Check((bool)Call(name, "CanLoadZones", (object)new[] { zone }), "Clean zone path was refused");
            zone.prefixes = guards[1].postfixes;
            Check(!(bool)Call(name, "CanLoadZones", (object)new[] { zone }), "Foreign zone patch was ignored");
            guards[1].postfixes = Array.Empty<Patch>();
            guards[0].transpilers = new[] { new Patch(hook, 0, "foreign") };
            Check(Rewrite(original).SequenceEqual(original), "Unexpected transpiler owner accepted");
            foreach (var wait in new[] { (1f, 8f, true), (5f, 8f, false), (6f, 10f, true), (9f, 8f, true), (float.NaN, 8f, true) })
                Check(!(bool)Call(name, "CanProbe", wait.Item1, wait.Item2, wait.Item3, 2f), "Ineligible wait accepted");
            Check((bool)Call(name, "CanProbe", 3f, 8f, true, 2f), "First local wait never eligible");
        }
        finally { Set(name, "_scope", null); }
    }

    private static void LocalTerrainRules()
    {
        const string name = "LocalTerrain";
        var original = M(typeof(WorldGenerator), "FindClosest");
        var search = PatchProcessor.GetOriginalInstructions(original);
        Check((bool)Call(name, "MatchesSearch", search), "The game's lake comparison was not recognized");
        search[21] = new CodeInstruction(OpCodes.Bgt_Un_S);
        Check(!(bool)Call(name, "MatchesSearch", search), "A changed tie policy was accepted");
        // The World parameter depends on default interface methods. Check that IL
        // in the game's Mono runtime (UnitySmokeProbe), outside .NET Framework.
        Check((bool)Call(name, "WorkerDependency", M(typeof(WorldGenerator), "GetRiverWeight")) &&
              !(bool)Call(name, "WorkerDependency", M(typeof(WorldGenerator), "Pregenerate")),
            "Worker dependency checks do not separate setup from height calculation");

        var gen = FormatterServices.GetUninitializedObject(typeof(WorldGenerator));
        var random = new Random(731);
        var origin = new UnityEngine.Vector2(0f, 0f);
        var points = new List<UnityEngine.Vector2>();
        void Compare(UnityEngine.Vector2 center)
        {
            int expected = (int)original.Invoke(gen, new object[] { points, center, 800f });
            int actual = (int)Call(name, "Nearest", points, center, 800f);
            Check(actual == expected, "Nearest lake changed from " + expected + " to " + actual);
        }
        Compare(origin);
        points.Add(origin);
        points.Add(new UnityEngine.Vector2(0.000001f, 0f));
        points.Add(new UnityEngine.Vector2(800f, 0f));
        Compare(origin);
        points.Add(new UnityEngine.Vector2(-500f, 0f));
        points.Add(new UnityEngine.Vector2(0f, 500f));
        Compare(origin);
        for (int iteration = 0; iteration < 500; iteration++)
        {
            points.Clear();
            for (int i = 0; i <= iteration; i++)
                points.Add(new UnityEngine.Vector2(random.Next(-10500, 10500), random.Next(-10500, 10500)));
            Compare(new UnityEngine.Vector2(random.Next(-10500, 10500), random.Next(-10500, 10500)));
        }
    }

    private static Type T(string name) => product.GetType("LoadTimeProfiler." + name, true);
    private static MethodInfo M(Type type, string name)
    {
        for (; type != null; type = type.BaseType)
        {
            MethodInfo method = type.GetMethod(name, Any | BindingFlags.DeclaredOnly);
            if (method != null) return method;
        }
        throw new MissingMethodException(name);
    }
    private static object Call(string type, string method, params object[] args) => M(T(type), method).Invoke(null, args);
    private static object Invoke(object instance, string method, params object[] args) => M(instance.GetType(), method).Invoke(instance, args);
    private static object Field(string type, string name) => T(type).GetField(name, Any).GetValue(null);
    private static void Set(string type, string name, object value) => T(type).GetField(name, Any).SetValue(null, value);
    private static object Property(object instance, string name) => instance.GetType().GetProperty(name, Any).GetValue(instance);
    private static object Create(Type type, params object[] args) => Activator.CreateInstance(type, Any, null, args, null);
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    private static void Feature(string name, object value) => Set("LoadTimeProfilerPatcher", "<" + name + ">k__BackingField", value);

    private static void PluginConflicts()
    {
        var plugins = BepInEx.Bootstrap.Chainloader.PluginInfos;
        const string localization = "com.maxsch.valheim.LocalizationCache";
        const string timeout = "com.maxsch.valheim.TimeoutLimit";
        bool Enabled(string property) => (bool)T("LoadTimeProfilerPatcher").GetProperty(property, Any).GetValue(null);
        Feature("LocalizationCacheEnabled", true);
        Feature("ConfigWriteCoalescingEnabled", true);
        Feature("ConnectionTimeoutSeconds", 120f);
        try
        {
            plugins.Add(localization + ".Other", (BepInEx.PluginInfo)Create(typeof(BepInEx.PluginInfo)));
            Call("RuntimeEntrypoint", "CheckPluginConflicts");
            Check(Enabled("LocalizationCacheEnabled") && Enabled("TimeoutProtectionEnabled"), "Unrelated GUID suppressed a feature");
            plugins.Add(localization, (BepInEx.PluginInfo)Create(typeof(BepInEx.PluginInfo)));
            Call("RuntimeEntrypoint", "CheckPluginConflicts");
            Check(!Enabled("LocalizationCacheEnabled") && Enabled("TimeoutProtectionEnabled"), "LocalizationCache affected timeouts");
            plugins.Add(timeout, (BepInEx.PluginInfo)Create(typeof(BepInEx.PluginInfo)));
            Call("RuntimeEntrypoint", "CheckPluginConflicts");
            Check(!Enabled("TimeoutProtectionEnabled") && Enabled("ConfigWriteCoalescingEnabled"), "TimeoutLimit overlap");
        }
        finally
        {
            plugins.Remove(localization + ".Other");
            plugins.Remove(localization);
            plugins.Remove(timeout);
            Feature("LocalizationCacheEnabled", true);
            Feature("ConnectionTimeoutSeconds", 120f);
        }
    }

    private static void PatcherConflict()
    {
        // This identity fixture lives until the test process exits, so run it last.
        const string type = "LoadTimeProfilerPatcher";
        Set(type, "_experiments", Enum.ToObject(T("ExperimentalOptimizations"), 15));
        var assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName("StartupAccelerator"), AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("fixture");
        Call(type, "CheckStartupAccelerator");
        Check(Convert.ToInt32(Field(type, "_experiments")) == 15, "A name alone disabled Harmony batching");
        module.DefineType("StartupAccelerator.StartupAccelerator", TypeAttributes.Public).CreateType();
        Call(type, "CheckStartupAccelerator");
        Check(Convert.ToInt32(Field(type, "_experiments")) == 14 &&
              !(bool)T(type).GetProperty("LocalizationCacheEnabled", Any).GetValue(null) &&
              !(bool)T(type).GetProperty("ConfigWriteCoalescingEnabled", Any).GetValue(null),
              "Patcher conflict failed to isolate the three overlapping features");
    }

    private static ConfigFile BeginConfig(string name)
    {
        Call("StartupAcceleration", "EndChainloader");
        Feature("ConfigWriteCoalescingEnabled", true);
        bool installed = (bool)Call("StartupAcceleration", "InstallConfigHooks");
        Check(installed, "Actual BepInEx config hooks could not be installed.");
        Set("StartupAcceleration", "_boundaryInstalled", true);
        Set("StartupAcceleration", "_configHooksInstalled", true);
        Call("StartupAcceleration", "BeginChainloader");
        return new ConfigFile(Path.Combine(scratch, name + ".cfg"), false);
    }

    private static void AutomaticSaves()
    {
        ConfigFile config = BeginConfig("automatic");
        ConfigEntry<int> entry = config.Bind("Test", "Value", 1, "fixture");
        entry.Value = 2;
        entry.Value = 3;
        Check(!File.Exists(config.ConfigFilePath), "Automatic writes were not deferred.");
        Call("StartupAcceleration", "EndChainloader");
        Check(File.ReadAllText(config.ConfigFilePath).Contains("Value = 3"), "Final value was not flushed.");
        string saved = File.ReadAllText(config.ConfigFilePath) + "\n# repeated cleanup sentinel\n";
        File.WriteAllText(config.ConfigFilePath, saved);
        Call("StartupAcceleration", "EndChainloader");
        Check(File.ReadAllText(config.ConfigFilePath) == saved, "Repeated cleanup wrote the file again.");
    }

    private static void ExplicitSave()
    {
        ConfigFile config = BeginConfig("explicit");
        config.Bind("Test", "Value", 7, "fixture");
        config.Save();
        Check(File.ReadAllText(config.ConfigFilePath).Contains("Value = 7"), "Explicit save was delayed.");
        string saved = File.ReadAllText(config.ConfigFilePath) + "\n# explicit save sentinel\n";
        File.WriteAllText(config.ConfigFilePath, saved);
        Call("StartupAcceleration", "EndChainloader");
        Check(File.ReadAllText(config.ConfigFilePath) == saved, "Already persisted changes were flushed again.");
    }

    private static void StaleSaveCompletion()
    {
        ConfigFile config = BeginConfig("stale");
        ConfigEntry<int> entry = config.Bind("Test", "Value", 1, "fixture");
        object[] before = { config, null };
        Call("StartupAcceleration", "BeforeConfigSave", before);
        entry.Value = 9;
        Call("StartupAcceleration", "ConfigSaveCompleted", config, true, before[1]);
        Call("StartupAcceleration", "EndChainloader");
        Check(File.ReadAllText(config.ConfigFilePath).Contains("Value = 9"), "An old completion discarded a newer write.");
    }

    private static void SkippedSaveCompletion()
    {
        ConfigFile config = BeginConfig("skipped");
        config.Bind("Test", "Value", 4, "fixture");
        object[] before = { config, null };
        Call("StartupAcceleration", "BeforeConfigSave", before);
        Call("StartupAcceleration", "ConfigSaveCompleted", config, false, before[1]);
        Call("StartupAcceleration", "EndChainloader");
        Check(File.ReadAllText(config.ConfigFilePath).Contains("Value = 4"), "Skipped original cleared pending data.");
    }

    private static long Token() => (long)T("WorkTiming").GetProperty("CurrentSession", Any).GetValue(null);

    private static int ActiveConnection()
    {
        object state = Field("TimelineProfiler", "Connection");
        return (bool)Property(state, "Active") ? (int)Property(state, "Generation") : 0;
    }

    private static void SummaryReport(bool callbacks)
    {
        Call("ProfilerLog", "Initialize");
        string log = (string)T("ProfilerLog").GetProperty("FilePath", Any).GetValue(null);
        try
        {
            Call("TimelineProfiler", "BeginConnection", "summary fixture", true);
            Check(ActiveConnection() != 0 && Token() == 0 &&
                  !(bool)Call("WorkTiming", "Record", 1L, "fixture", "test", 1d, "ok"),
                "Summary profiling published a detailed work session.");
            Call("DeepLobbyAttributionProfiler", "BeginTarget", DeepTarget);
            Check(StackCount("_activePhases") == (callbacks ? 1 : 0), "Unexpected callback timing policy.");
            Call("DeepLobbyAttributionProfiler", "EndTarget", DeepTarget);
            var connect = typeof(ZNet).GetMethod("ClientConnect", Any);
            Call("LifecyclePatches", "Enter", connect, Array.Empty<object>());
            Call("LifecyclePatches", "Exit", connect, null);
            var rpc = typeof(ServerSync.ConfigSync).GetMethod("RPC_FromServerConfigSync", Any);
            Check(Harmony.GetPatchInfo(rpc)?.Owners.Contains("sighsorry.LoadTimeProfiler.loading-work") != true,
                "Summary profiling installed ServerSync timing.");
            Call("TimelineProfiler", "AbortConnection", "fixture rejection");
        }
        finally
        {
            Call("TimelineProfiler", "CancelConnection", "cleanup");
            Call("ProfilerLog", "DisposeWriter");
        }
        string text = File.ReadAllText(log);
        Check(text.Contains("[Stages]") && text.Contains("Reason: fixture rejection") &&
              text.Contains("Failure detected after ") && text.Contains("Return took "),
            "Summary report lost failure timing or the stage summary.");
        Check(!text.Contains("[summary]") && !text.Contains("\t"), "Summary report included detailed tables.");
    }

    private static void WithProfiling(string mode, Action test)
    {
        string path = Path.Combine(scratch, mode + ".cfg");
        File.WriteAllText(path, "[General]\nProfiling = " + mode + "\n");
        Action<string> ignore = _ => { };
        using (var config = (IDisposable)Create(T("ModConfiguration"), path, ignore, ignore))
        {
            var previous = Field("LoadTimeProfilerPatcher", "_configuration");
            var enabled = T("LoadTimeProfilerPatcher").GetProperty("ProfilingEnabled", Any).GetValue(null);
            Set("LoadTimeProfilerPatcher", "_configuration", config);
            try
            {
                Feature("ProfilingEnabled", Property(Property(config, "StartupSettings"), "ProfilingEnabled"));
                test();
            }
            finally
            {
                Feature("ProfilingEnabled", enabled);
                Set("LoadTimeProfilerPatcher", "_configuration", previous);
            }
        }
    }

    private static void HeaderAndRanking(bool detailed)
    {
        string Format(double ms) => (string)Call("ProfileRows", "Time", ms);
        Check(Format(0.875d) == (detailed ? "0.000875 s" : "<0.01 s"), "unexpected sub-centisecond display");
        Check(Format(64567.89d) == (detailed ? "64.567890 s" : "64.57 s"), "unexpected display precision");
        Feature("IsDedicatedServer", false);
        Call("ProfilerLog", "Initialize");
        string log = (string)T("ProfilerLog").GetProperty("FilePath", Any).GetValue(null);
        try
        {
            object startup = Enum.Parse(T("ProfileSession"), "Startup");
            object connection = Enum.Parse(T("ProfileSession"), "Connection");
            Call("ProfilerLog", "UpdateTotal", startup, 1, "42.23 s", true);
            Call("ProfilerLog", "UpdateTotal", connection, 1, "1500.00 s", true);
            object rows = Create(T("ProfileRows"), connection, 1);
            var samples = Enumerable.Range(1, 12).Select(i => ("plugin-" + i.ToString("D2"), 100d * i)).ToArray();
            Invoke(rows, "Ranking", "Ranking fixture", samples);
            double cutoff = detailed ? 10d : 100d;
            Invoke(rows, "Ranking", "Boundary fixture", new[] { ("included", cutoff), ("tiny", cutoff - 0.001d) });
            Invoke(rows, "Line", "Unicode fixture \uD55C\uAE00");
            Invoke(rows, "Write");
            Call("ProfilerLog", "UpdateTotal", connection, 3, "1.00 s", true);
            Call("ProfilerLog", "UpdateTotal", connection, 2, "stale", true);
            Call("ProfilerLog", "WriteLine", "append fixture");
        }
        finally { Call("ProfilerLog", "DisposeWriter"); }
        string[] lines = File.ReadAllLines(log);
        Check(lines.Contains("Report format: 2") == detailed && lines.Contains("Build: Detailed") == detailed,
            "Report header does not match the selected mode.");
        Check(lines.Single(l => l.StartsWith("Start to Lobby")).TrimEnd().EndsWith("42.23 s") &&
            lines.Single(l => l.StartsWith("Lobby to World (latest)")).TrimEnd().EndsWith("1.00 s"),
            "latest totals missing, stale or overwritten");
        string[] ranking = lines.Where(l => l.Contains("plugin-")).ToArray();
        Check(ranking.Length == 10 && ranking[0].EndsWith("plugin-12") && ranking[9].EndsWith("plugin-03") &&
            lines.Any(l => l.EndsWith("included")) && !lines.Any(l => l.EndsWith("tiny")),
            "ranking count, order or threshold changed");
        Check(lines.Contains("Unicode fixture \uD55C\uAE00") && lines.Last() == "append fixture",
            "in-place total update damaged the previous report or following append");
    }

    private static void EntryBoundaries()
    {
        Feature("ProfilingEnabled", true);
        Feature("IsDedicatedServer", false);
        Call("TimelineProfiler", "CancelConnection", "end prior fixture");
        MethodInfo direct = typeof(FejdStartup).GetMethod("LoadMainScene", Any);
        MethodInfo transition = typeof(FejdStartup).GetMethod("TransitionToMainScene", Any);
        Call("LifecyclePatches", "Enter", direct, Array.Empty<object>());
        int first = ActiveConnection();
        Check(first != 0, "direct load did not start a session");
        Call("LifecyclePatches", "Exit", direct, new InvalidOperationException());
        Check(ActiveConnection() == 0, "failed load left a session open");
        Check(Field("TypeLookupCache", "_scope") == null, "failed load left the world index active");
        Call("LifecyclePatches", "Enter", transition, Array.Empty<object>());
        int retry = ActiveConnection();
        Call("LifecyclePatches", "Exit", transition, null);
        Call("LifecyclePatches", "Enter", direct, Array.Empty<object>());
        Check(retry != 0 && retry != first && ActiveConnection() == retry, "transition was restarted by LoadMainScene");
        Call("LifecyclePatches", "Exit", direct, null);
        Call("TimelineProfiler", "CancelConnection", "done");
        MethodInfo menu = typeof(FejdStartup).GetMethod("Awake", Any);
        Call("LifecyclePatches", "Enter", menu, Array.Empty<object>());
        Call("LifecyclePatches", "Exit", menu, null);
        Check(Field("TypeLookupCache", "_scope") == null, "menu return retained the world index");
        Feature("ProfilingEnabled", false);
        Call("LifecyclePatches", "Enter", direct, Array.Empty<object>());
        Check(ActiveConnection() == 0, "Off started a session");
        Check(Field("TypeLookupCache", "_scope") != null, "Off disabled automatic type lookup");
        Call("LifecyclePatches", "Exit", direct, new InvalidOperationException());
        Check(Field("TypeLookupCache", "_scope") == null, "Off skipped world index cleanup");
    }

    private static void ConnectionSync()
    {
        Feature("ProfilingEnabled", true);
        Call("ProfilerLog", "Initialize");
        string log = (string)T("ProfilerLog").GetProperty("FilePath", Any).GetValue(null);
        MethodBase Target(Type type, string name) => type.GetMethod(name, Any);
        void Enter(MethodBase method) => Call("LifecyclePatches", "Enter", method, Array.Empty<object>());
        void Exit(MethodBase method) => Call("LifecyclePatches", "Exit", method, null);
        var rpc = Target(typeof(ServerSync.ConfigSync), "RPC_FromServerConfigSync");
        var peer = Target(typeof(ZNet), "RPC_PeerInfo");
        var sync = new ServerSync.ConfigSync(new ConfigFile(Path.Combine(scratch, "sync.cfg"), false));
        var package = new ZPackage(new byte[] { 1, 2, 3, 4 });
        try
        {
            Call("TimelineProfiler", "BeginConnection", "fixture", true);
            var connect = Target(typeof(ZNet), "ClientConnect");
            Check(Harmony.GetPatchInfo(rpc)?.Owners.Contains("sighsorry.LoadTimeProfiler.loading-work") != true,
                "sync hook active before a remote join");
            Enter(connect);
            Exit(connect);
            Check(Harmony.GetPatchInfo(rpc)?.Owners.Contains("sighsorry.LoadTimeProfiler.loading-work") == true,
                "merged ServerSync receive hook missing");
            var connected = Target(typeof(ZNet), "OnNewConnection");
            Enter(connected);
            Exit(connected);
            sync.Receive(package);
            sync.Receive(package);
            Check(package.GetPos() == 0, "profiler consumed package data");
            Enter(peer);
            sync.Receive(package);
            Exit(peer);
            var expected = new InvalidOperationException("fixture");
            sync.Error = expected;
            try { sync.Receive(package); throw new Exception("receive exception was suppressed"); }
            catch (InvalidOperationException ex) when (ex == expected) { }
            var request = Target(typeof(Game), "RequestRespawn");
            Enter(request);
            Exit(request);
            Call("TimelineProfiler", "CancelConnection", "first");
            Check(!Harmony.HasAnyPatches("sighsorry.LoadTimeProfiler.loading-work"), "temporary hooks leaked");
            Call("TimelineProfiler", "BeginConnection", "retry", true);
            Enter(connect);
            Exit(connect);
            Call("TimelineProfiler", "CancelConnection", "second");
        }
        finally
        {
            Call("TimelineProfiler", "CancelConnection", "cleanup");
            Call("ProfilerLog", "DisposeWriter");
        }
        string text = File.ReadAllText(log);
        var rows = text.Split('\n').Where(l => l.StartsWith("fixture.sync\t")).Select(l => l.Split('\t')).ToArray();
        Check(rows.Length == 3 && rows.Any(r => r[2] == "beforePeerInfo" && r[3] == "2" && r[4] == "8" &&
            r[7] == "2" && r[9] == "2") && rows.Any(r => r[2] == "insidePeerInfo") &&
            rows.Any(r => r[2] == "afterPeerInfo" && r[11] == "1"), "phase, counts or failures incorrect: " + string.Join(";", rows.Select(r => string.Join(",", r))));
        string retry = text.Substring(text.LastIndexOf("[connection]", StringComparison.Ordinal));
        Check(text.Contains("beforeOtherSeconds\t") && text.Contains("afterSyncSeconds\t") &&
              retry.Contains("packets\t0") && !retry.Contains("peerInfoSeconds"), "markers leaked or fabricated");
    }

    private static void WorkReports()
    {
        Feature("ProfilingEnabled", true);
        Call("ProfilerLog", "Initialize");
        string log = (string)T("ProfilerLog").GetProperty("FilePath", Any).GetValue(null);
        object startup = Enum.Parse(T("ProfileSession"), "Startup");
        Call("Observation", "Begin", startup, 55, 0d);
        long token = Token();
        bool Record(double ms) => (bool)Call("WorkTiming", "Record", token, "fixture", "file \"A\"\\B", ms, "hit");
        Check(Record(0.125) && Record(0.875) && !Record(double.NaN) && !Record(-1), "invalid samples");
        ((Action)Call("Observation", "Finish", startup, 55, "completed", 10d))();
        Check(!Record(1), "expired token accepted");
        string ReadLog()
        {
            using (var stream = File.Open(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
        }
        string text = ReadLog();
        Check(!File.Exists(Path.ChangeExtension(log, ".jsonl")), "unexpected sidecar");
        Check(text.Contains("[Startup #55]") && text.Contains("[work]") && text.Contains("totalSeconds") &&
            text.Contains("0.001000\t2\t0.000125\t0.000875\tloading\tfixture\tfile \"A\"\\\\B\thit"),
            "work text mismatch: " + text);
        Call("Observation", "Begin", startup, 56, 0d);
        token = Token();
        Check(Record(2), "new session rejected work");
        ((Action)Call("Observation", "Finish", startup, 56, "completed", 11d))();
        string appended = ReadLog();
        Check(appended.StartsWith(text) && appended.Contains("[Startup #56]"), "second session missing");
        Call("ProfilerLog", "DisposeWriter");
    }

    private static void Retention()
    {
        string dir = Directory.CreateDirectory(Path.Combine(scratch, "retention")).FullName;
        for (int i = 0; i < 23; i++)
        {
            string path = Path.Combine(dir, i + ".log");
            File.WriteAllText(path, "fixture");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.Date.AddMinutes(i));
        }
        string previous = Path.Combine(dir, "0.jsonl");
        File.WriteAllText(previous, "{\"schema\":1,\"session\":\"Startup\"}");
        Call("ProfilerLog", "RetainNewestLogs", (object)new DirectoryInfo(dir).GetFiles("*.log"), 20);
        Check(Directory.GetFiles(dir, "*.log").Length == 20 && !File.Exists(Path.Combine(dir, "2.log")) &&
            File.Exists(Path.Combine(dir, "3.log")) && File.Exists(previous), "incorrect retention");
    }

    private static int _foreignCalls;

    // This fixture owns its prefix independently. Skip scanning the test assembly.
    private static bool ForeignPatchAllPrefix()
    {
        _foreignCalls++;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int BatchTarget() => 17;
    private static void BatchPrefix(out int __state) => __state = 21;
    private static void BatchPostfix(int __state, ref int __result) => __result += __state;

    // Only PatchAll(Type) opts into unannotated classes. Assembly discovery in the
    // other fixtures must not install this patch on its own.
    private static int _batchCalls;
    private static class BatchClass
    {
        private static MethodBase TargetMethod() => typeof(RegressionTests).GetMethod(nameof(BatchTarget), Any);
        private static void Postfix() => ++_batchCalls;
    }

    private static void FirstBuild()
    {
        var method = typeof(GameCamera).GetMethod("LateUpdate", Any);
        var info = new PatchInfo();
        var hook = new Patch(new HarmonyMethod(typeof(RegressionTests), nameof(BatchPrefix)), 0, "test");
        bool Queue() => (bool)Call("HarmonyBuilds", "TryQueue", method, info);
        Call("HarmonyBuilds", "Begin", false, true);
        try
        {
            lock (Field("HarmonyBuilds", "_locker"))
            {
                int protects = 0;
                var guard = new Action<MethodBase, RuntimeMethodHandle>((m, h) =>
                {
                    Check(m == method && h.Equals(method.MethodHandle), "unexpected inlining guard target");
                    ++protects;
                });
                info.prefixes = new[] { hook };
                Set("HarmonyBuilds", "_preventInlining", guard);
                Check(!Queue(), "first build deferred outside plugin initialization");
                Set("HarmonyBuilds", "_pluginDepth", 1);
                info.transpilers = new[] { hook };
                Check(!Queue() && protects == 0, "first IL registration was delayed");
                info.transpilers = Array.Empty<Patch>();
                Set("HarmonyBuilds", "_preventInlining", null);
                Check(!Queue(), "first build delayed without a supported runtime");
                Set("HarmonyBuilds", "_preventInlining", guard);
                Check(Queue() && protects == 1, "first simple registration did not use the guard");
                info.postfixes = new[] { hook };
                Check(Queue() && protects == 1, "additional registration repeated the guard");
                info.prefixes = Array.Empty<Patch>();
                Check(!Queue(), "pending registration removal did not force a build");
                object[] args = { method, null };
                Call("HarmonyBuilds", "Before", args);
                Call("HarmonyBuilds", "After", method, info, null, new Exception("test failure"), args[1]);
                Check(!(bool)Field("HarmonyBuilds", "_batch") && (int)Field("HarmonyBuilds", "_failures") == 1,
                    "a failed synchronous replacement hid pending work");
            }
        }
        finally
        {
            ((HashSet<MethodBase>)Field("HarmonyBuilds", "Pending")).Remove(method);
            Call("HarmonyBuilds", "End");
        }
    }

    private static void BatchTiming()
    {
        var method = typeof(RegressionTests).GetMethod(nameof(BatchTarget), Any);
        var owner = new Harmony("test.batch.direct");
        var classes = new Harmony("test.batch.class");
        var wrapper = typeof(Harmony).Assembly.GetType("HarmonyLib.PatchFunctions").GetMethod("UpdateWrapper", Any);
        try
        {
            Check((bool)Call("HarmonyBuilds", "Eligible", typeof(FejdStartup).GetMethod("Start", Any)) &&
                (bool)Call("HarmonyBuilds", "Eligible", typeof(ZNet).GetMethod("Awake", Any)) &&
                !(bool)Call("HarmonyBuilds", "Eligible", method), "unexpected callback selection");
            Call("HarmonyBuilds", "Begin", true, true);
            Check((bool)Field("HarmonyBuilds", "_batch"), "class routing not installed");
            var replacement = owner.Patch(method, new HarmonyMethod(typeof(RegressionTests), nameof(BatchPrefix)),
                new HarmonyMethod(typeof(RegressionTests), nameof(BatchPostfix)));
            Check(replacement != null && BatchTarget() == 38, "manual patch was delayed or state changed");
            // Simulate a previously detoured game method in a plugin construction window.
            var built = (IDictionary)Field("HarmonyBuilds", "Snapshots");
            void Seed()
            {
                Set("HarmonyBuilds", "_pluginDepth", 1);
                built[method] = Activator.CreateInstance(built.GetType().GetGenericArguments()[1], Any, null,
                    new object[] { method.ToPatchInfo() }, null);
            }
            Seed();
            _batchCalls = 0;
            // A direct PatchAll(Type) call in this fixture can be inlined before Begin installs its hooks.
            var all = typeof(Harmony).GetMethod("PatchAll", new[] { typeof(Type) });
            all.Invoke(classes, new object[] { typeof(BatchClass) });
            Check((int)Field("HarmonyBuilds", "_queued") == 1 && BatchTarget() == 38 && _batchCalls == 0,
                "class job not queued");
            classes.Unpatch(method, HarmonyPatchType.All, classes.Id);
            Check(BatchTarget() == 38 && ((HashSet<MethodBase>)Field("HarmonyBuilds", "Pending")).Count == 0,
                "unpatch did not supersede pending build");
            Seed();
            all.Invoke(classes, new object[] { typeof(BatchClass) });
            Call("HarmonyBuilds", "LeavePlugin", false);
            Check((int)Field("HarmonyBuilds", "_flushed") == 1, "plugin did not flush before loader end");
            Call("HarmonyBuilds", "End");
            Call("HarmonyBuilds", "End");
            Check(BatchTarget() == 38 && _batchCalls == 1 && (int)Field("HarmonyBuilds", "_flushed") == 1, "flush lost state or duplicated job");
            Check(Harmony.GetPatchInfo(wrapper)?.Owners.Contains("sighsorry.LoadTimeProfiler.builds") != true,
                "wrapper hook still installed");
            var timing = ((IDictionary)Field("HarmonyBuilds", "Timings"))[method];
            Check(timing != null && (int)timing.GetType().GetField("Count", Any).GetValue(timing) == 3,
                "wrapper timing included deferred jobs or missed a rebuild");
            Call("HarmonyBuilds", "Begin", false, true);
            Seed();
            // Simulate a direct class processor called by an outer PatchAll's prepare method.
            Set("HarmonyBuilds", "_patchAllDepth", 1);
            Set("HarmonyBuilds", "_classDepth", 1);
            var nested = classes.CreateClassProcessor(typeof(BatchClass), true).Patch();
            Check(nested.Count == 1 && nested[0] != null && (int)Field("HarmonyBuilds", "_queued") == 0,
                "nested class processor lost its replacement");
            Call("HarmonyBuilds", "End");
            classes.Unpatch(method, HarmonyPatchType.All, classes.Id);
            Call("HarmonyBuilds", "Begin", false, true);
            Seed();
            all.Invoke(classes, new object[] { typeof(BatchClass) });
            var build = (Func<MethodBase, PatchInfo, MethodInfo>)Field("HarmonyBuilds", "_build");
            int attempts = 0;
            Set("HarmonyBuilds", "_build", new Func<MethodBase, PatchInfo, MethodInfo>((target, info) =>
            {
                if (++attempts == 1) throw new InvalidOperationException("test transient build error");
                return build(target, info);
            }));
            try { Call("HarmonyBuilds", "LeavePlugin", false); }
            finally { Set("HarmonyBuilds", "_build", build); }
            _batchCalls = 0;
            Check(attempts == 2 && !(bool)Field("HarmonyBuilds", "_batch") &&
                  (int)Field("HarmonyBuilds", "_recovered") == 1 && (int)Field("HarmonyBuilds", "_failures") == 0 &&
                  BatchTarget() == 38 && _batchCalls == 1, "transient failure did not recover once with live state");
            Call("HarmonyBuilds", "End");
        }
        finally
        {
            Call("HarmonyBuilds", "End");
            classes.Unpatch(method, HarmonyPatchType.All, classes.Id);
            owner.Unpatch(method, HarmonyPatchType.All, owner.Id);
        }
    }

    private static void PatchAllTiming()
    {
        MethodInfo method = typeof(Harmony).GetMethod("PatchAll", new[] { typeof(Assembly) });
        int Before() => Harmony.GetPatchInfo(method)?.Owners.Count ?? 0;
        var foreign = new Harmony("fixture.independent-owner");
        _foreignCalls = 0;
        foreign.Patch(method, prefix: new HarmonyMethod(typeof(RegressionTests), nameof(ForeignPatchAllPrefix)));
        try
        {
            int initial = Before();
            Call("ReferenceProbes", "BeginStartup");
            try
            {
                Check(Before() == initial + 1, "PatchAll timing not installed");
                foreign.PatchAll(typeof(RegressionTests).Assembly);
            }
            finally { Call("ReferenceProbes", "EndStartup"); }
            Check(Before() == initial && Harmony.GetPatchInfo(method).Owners.Contains(foreign.Id),
                "PatchAll cleanup changed owners");
            foreign.PatchAll(typeof(RegressionTests).Assembly);
            Check(_foreignCalls == 2, "foreign prefix lost during timing or cleanup");
        }
        finally { foreign.Unpatch(method, HarmonyPatchType.All, foreign.Id); }
    }

    private static void StartInstrumentation()
    {
        object identity = Create(T("ChainloaderProfiler+PluginIdentity"), "fixture", "Fixture");
        Call("ChainloaderProfiler", "InstrumentStart", typeof(StartFixture), identity);
        Call("ChainloaderProfiler", "InstrumentStart", typeof(StartFixture), identity);
        Call("ChainloaderProfiler", "ResetSession");
        Call("ChainloaderProfiler", "InstrumentStart", typeof(StartFixture), identity);
        Patches patches = Harmony.GetPatchInfo(typeof(StartFixture).GetMethod("Start"));
        Check(patches != null && patches.Prefixes.Count == 1 && patches.Finalizers.Count == 1,
            "Duplicate discovery/session reset changed patch count.");
    }

    private static void BackupDiskSettings()
    {
        string folder = BepInEx.Paths.BepInExRootPath;
        string log = Path.Combine(folder, "LogOutput.log");
        File.Delete(log);
        Call("ProfilerLog", "BackupLogOutput");
        File.WriteAllText(log, "");
        Call("ProfilerLog", "BackupLogOutput");
        File.WriteAllText(log, "previous");
        foreach (string option in new[] { "Enabled = false", "AppendLog = true" })
        {
            string settings = "[Logging.Disk]\n" + option + "\n[Other]\nEnabled = true\nAppendLog = false\n";
            File.WriteAllText(BepInEx.Paths.BepInExConfigPath, settings);
            Call("ProfilerLog", "BackupLogOutput");
            Check(File.ReadAllText(BepInEx.Paths.BepInExConfigPath) == settings, "BepInEx.cfg was rewritten");
        }
        Check(Directory.GetFiles(folder).Length == 1 && File.ReadAllText(log) == "previous" &&
            !Directory.Exists(Path.Combine(BepInEx.Paths.ConfigPath, "LoadTimeProfiler", "LogOutput")),
            "unexpected backup or modified source");
    }

    private static void BackupRetention()
    {
        string folder = BepInEx.Paths.BepInExRootPath;
        string log = Path.Combine(folder, "LogOutput.log");
        string oldFolder = Directory.CreateDirectory(Path.Combine(BepInEx.Paths.ConfigPath, "LoadTimeProfiler", "LogOutput")).FullName;
        string report = Path.Combine(BepInEx.Paths.ConfigPath, "LoadTimeProfiler", "unrelated.log");
        string archived = Path.Combine(oldFolder, "LogOutput_2026-01-02_03-04-05.log");
        File.WriteAllText(report, "report");
        File.WriteAllText(archived, "archive");
        File.WriteAllText(BepInEx.Paths.BepInExConfigPath, "[Logging.Disk]\nEnabled = true\nAppendLog = false\n");
        DateTime previous = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local);
        string[] unrelated = { "LogOutput_2026-01-02_03-04-00.log", "LogOutput.log.1", "LogOutput_LTP_notes.log",
            "LogOutput_LTP_2026-02-30_03-04-00.log", "LogOutput_LTP_2026-01-02_03-04-00_1.log" };
        foreach (string name in unrelated)
        {
            string file = Path.Combine(folder, name);
            File.WriteAllText(file, name);
            File.SetLastWriteTime(file, previous.AddDays(-1));
        }
        string prefix = Path.Combine(folder, "LogOutput_LTP_2026-01-02_03-04-");
        for (int i = 0; i < 20; i++)
        {
            string old = prefix + i.ToString("D2") + ".log";
            File.WriteAllText(old, i.ToString());
            File.SetLastWriteTime(old, previous.AddSeconds(i));
        }
        byte[] contents = { 0, 13, 10, 255, 42 };
        File.WriteAllBytes(log, contents);
        File.SetLastWriteTime(log, previous);
        int expectedCount = 20 + 1 + unrelated.Length;
        using (File.Open(log, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            try { Call("ProfilerLog", "BackupLogOutput"); }
            catch (TargetInvocationException ex) when (ex.InnerException is IOException) { }
        }
        Check(Directory.GetFiles(folder).Length == expectedCount && File.Exists(prefix + "00.log"),
            "a busy log caused rotation or a partial copy");
        // A directory at the intended final path forces a failure after the temporary copy.
        string target = prefix + "05_2.log";
        Directory.CreateDirectory(target);
        try { Call("ProfilerLog", "BackupLogOutput"); }
        catch (TargetInvocationException ex) when (ex.InnerException is IOException || ex.InnerException is UnauthorizedAccessException) { }
        Directory.Delete(target);
        Check(Directory.GetFiles(folder).Length == expectedCount && File.Exists(prefix + "00.log"),
            "a failed backup removed an older log or left temporary data");
        Call("ProfilerLog", "BackupLogOutput");
        Check(File.ReadAllBytes(log).SequenceEqual(contents) &&
            File.ReadAllBytes(target).SequenceEqual(contents) &&
            File.ReadAllText(prefix + "05.log") == "5",
            "a same-second backup changed the source or replaced a previous backup");
        Check(Directory.GetFiles(folder).Length == expectedCount && !File.Exists(prefix + "00.log") &&
            File.Exists(prefix + "01.log"), "incorrect backup retention");
        File.SetLastWriteTime(target, previous.AddMinutes(-1));
        Call("ProfilerLog", "BackupLogOutput");
        Check(Directory.GetFiles(folder).Length == expectedCount && !File.Exists(target) &&
            File.ReadAllBytes(prefix + "05_3.log").SequenceEqual(contents), "numbered backups escaped retention");
        Check(File.ReadAllText(report) == "report" && File.ReadAllText(archived) == "archive" &&
            unrelated.All(name => File.ReadAllText(Path.Combine(folder, name)) == name), "an unrelated log changed");
    }

    private static void InitializationOnce()
    {
        Call("ChainloaderProfiler", "ResetSession");
        object state = Create(T("ChainloaderProfiler+PluginInitializationState"), typeof(StartFixture), Create(T("ChainloaderProfiler+PluginIdentity"), "fixture", "Fixture"),
            System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency);
        Call("ChainloaderProfiler", "CompletePlugin", state);
        IDictionary timings = (IDictionary)Field("ChainloaderProfiler", "Initializations");
        object first = timings["fixture"];
        Call("ChainloaderProfiler", "CompletePlugin", state);
        Check(first != null && (int)Property(timings["fixture"], "Count") == 1, "duplicate completion changed initialization time");
        Call("ChainloaderProfiler", "ResetSession");
        Check(timings.Count == 0, "initializations survived reset");
    }

    private static MethodInfo DeepTarget => typeof(ObjectDB).GetMethod("Awake", Any);
    private static MethodInfo InnerTarget => typeof(ZNetScene).GetMethod("Awake", Any);
    private static void BeginDeep()
    {
        Feature("ProfilingEnabled", true);
        Feature("IsDedicatedServer", false);
        Call("TimelineProfiler", "BeginConnection", "regression fixture", true);
        Call("DeepLobbyAttributionProfiler", "BeginTarget", DeepTarget);
    }
    private static int StackCount(string name) => ((ICollection)Field("DeepLobbyAttributionProfiler", name))?.Count ?? 0;
    private static object BeginCallback()
    {
        MethodInfo callback = typeof(RegressionTests).GetMethod("CallbackFixture", Any);
        object identity = Create(T("DeepLobbyAttributionProfiler+PluginIdentity"), "fixture", "Fixture");
        ((IDictionary)Field("DeepLobbyAttributionProfiler", "CallbackOwners"))[callback] = identity;
        object[] args = { callback, null };
        Call("DeepLobbyAttributionProfiler", "ProfiledCallbackPrefix", args);
        Check(args[1] != null, "Callback capture did not begin.");
        return args[1];
    }

    private static void UnrelatedLifecycle()
    {
        BeginDeep();
        object callback = BeginCallback();
        Call("DeepLobbyAttributionProfiler", "EndTarget", typeof(Game).GetMethod("RequestRespawn", Any));
        Check(StackCount("_activePhases") == 1 && StackCount("_activeCallbacks") == 1,
            "An unrelated lifecycle exit erased its enclosing deep scope.");
        Call("DeepLobbyAttributionProfiler", "ProfiledCallbackFinalizer", callback, null);
        Call("DeepLobbyAttributionProfiler", "EndTarget", DeepTarget);
        Check(StackCount("_activeCallbacks") == 0 && StackCount("_activePhases") == 0, "Scope did not close.");
    }

    private static void NestedDeepScope() => AssertNestedScope(InnerTarget);

    private static void AssertNestedScope(MethodBase nestedTarget)
    {
        BeginDeep();
        object outer = BeginCallback();
        Call("DeepLobbyAttributionProfiler", "BeginTarget", nestedTarget);
        object inner = BeginCallback();
        Call("DeepLobbyAttributionProfiler", "ProfiledCallbackFinalizer", inner, null);
        Call("DeepLobbyAttributionProfiler", "EndTarget", nestedTarget);
        Check(StackCount("_activeCallbacks") == 1 && StackCount("_activePhases") == 1,
            "Nested phase completion erased a still-running outer callback.");
        long previousChildTicks = (long)Property(outer, "ChildTicks");
        object subsequentChild = BeginCallback();
        System.Threading.Thread.SpinWait(1000);
        Call("DeepLobbyAttributionProfiler", "ProfiledCallbackFinalizer", subsequentChild, null);
        Check((long)Property(outer, "ChildTicks") > previousChildTicks,
            "A later child callback no longer contributes to the parent's exclusive-time accounting.");
        Exception original = new InvalidOperationException("fixture exception");
        Check(ReferenceEquals(Call("DeepLobbyAttributionProfiler", "ProfiledCallbackFinalizer", outer, original), original),
            "Callback finalizer changed the original exception.");
        Call("DeepLobbyAttributionProfiler", "EndTarget", DeepTarget);
        Check(StackCount("_activeCallbacks") == 0 && StackCount("_activePhases") == 0, "Nested scopes leaked.");
    }

    private static void MismatchedDeepScope()
    {
        BeginDeep();
        BeginCallback();
        Call("DeepLobbyAttributionProfiler", "EndTarget", InnerTarget);
        Check(StackCount("_activeCallbacks") == 0 && StackCount("_activePhases") == 0,
            "Mismatched tracked targets no longer clear corrupt state.");
    }

    private static void SupportedIdentities()
    {
        string[] names = { "ItemManager.LocalizeKey", "PieceManager.LocalizeKey", "CreatureManager.LocalizeKey",
            "StatusEffectManager.LocalizeKey", "SkillManager.Skill+LocalizeKey" };
        ModuleBuilder module = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName("IdentityFixtures"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("main");
        foreach (string name in names.Concat(new[] { "itemmanager.LocalizeKey", "Other.LocalizeKey", "SkillManager.LocalizeKey" }))
        {
            Type fixture;
            int separator = name.IndexOf('+');
            if (separator >= 0)
            {
                TypeBuilder outer = module.DefineType(name.Substring(0, separator), TypeAttributes.Public);
                TypeBuilder nested = outer.DefineNestedType(name.Substring(separator + 1), TypeAttributes.NestedPublic);
                outer.CreateType();
                fixture = nested.CreateType();
            }
            else fixture = module.DefineType(name, TypeAttributes.Public).CreateType();
            bool accepted = (bool)M(T("LocalizeKeyLocalizationAdapter"), "IsKnownManagerLocalizeKey").Invoke(null, new object[] { fixture });
            Check(accepted == names.Contains(name), "Identity policy changed for " + name);
        }
    }

    private static Localization NewLocalization()
    {
        var instance = (Localization)FormatterServices.GetUninitializedObject(typeof(Localization));
        typeof(Localization).GetField("m_translations", Any).SetValue(instance, new Dictionary<string, string>());
        return instance;
    }
    private static Dictionary<string, string> Words(Localization instance) =>
        (Dictionary<string, string>)typeof(Localization).GetField("m_translations", Any).GetValue(instance);
    private static object NewAdapter()
    {
        Feature("LocalizationCacheEnabled", true);
        Set("LocalizationAcceleration", "_installed", true);
        Set("LocalizationAcceleration", "_directReplaySafety", 1);
        Set("LocalizationAdapterRegistry", "_startupScopeActive", true);
        KeyFixture.Keys.Clear();
        return Create(T("LocalizeKeyLocalizationAdapter"), typeof(RegressionTests).GetMethod("CallbackFixture", Any),
            new MethodBase[0], typeof(KeyFixture).GetField("Keys"), typeof(KeyFixture).GetField("Localizations"));
    }
    private static object Capture(object adapter, Localization instance, string language)
    {
        object[] args = { instance, language, null };
        Check((bool)Invoke(adapter, "Before", args) && args[2] != null, "Expected an original producer capture.");
        return args[2];
    }
    private static void CompleteCapture(object adapter, object state, string value)
    {
        ((IList)Property(state, "Writes")).Add(Create(T("LocalizationAcceleration+WriteOperation"), "fixture", value));
        Invoke(adapter, "Complete", state, true);
    }

    private static void LocalizeKeyReplay()
    {
        object adapter = NewAdapter();
        Localization instance = NewLocalization();
        CompleteCapture(adapter, Capture(adapter, instance, "English"), "hello");
        CompleteCapture(adapter, Capture(adapter, instance, "Korean"), "annyeong");
        foreach (string language in new[] { "English", "Korean" })
        {
            object[] args = { instance, language, null };
            Check(!(bool)Invoke(adapter, "Before", args), "Cached producer was not replayed.");
            Check(Words(instance)["fixture"] == (language == "English" ? "hello" : "annyeong"), "Language caches mixed.");
        }
        Invoke(adapter, "ClearStartupCache");
        Capture(adapter, instance, "English");
        Set("LocalizationAdapterRegistry", "_startupScopeActive", false);
        object[] closed = { instance, "English", null };
        Check((bool)Invoke(adapter, "Before", closed) && closed[2] == null, "Closed startup scope still captures.");
    }

    private static void LocalizeKeyMutation()
    {
        object adapter = NewAdapter();
        Localization instance = NewLocalization();
        object old = Capture(adapter, instance, "English");
        Invoke(adapter, "Invalidate");
        CompleteCapture(adapter, old, "stale");
        object current = Capture(adapter, instance, "English");
        CompleteCapture(adapter, current, "current");
        KeyFixture.Keys.Add(new KeyFixture());
        KeyFixture.Keys[0].Localizations["alias"] = "other";
        Invoke(adapter, "Invalidate");
        object[] alias = { instance, "English", null };
        Check((bool)Invoke(adapter, "Before", alias) && alias[2] == null, "Alias generation was cached.");
        Invoke(adapter, "ClearStartupCache");
        alias[2] = null;
        Check((bool)Invoke(adapter, "Before", alias) && alias[2] == null, "Cache cleanup forgot the active alias policy.");
        KeyFixture.Keys[0].Localizations.Remove("alias");
        Invoke(adapter, "Invalidate");
        Capture(adapter, instance, "English");
    }

    public sealed class StartFixture { [MethodImpl(MethodImplOptions.NoInlining)] public void Start() { } }
    public sealed class KeyFixture
    {
        public static List<KeyFixture> Keys = new List<KeyFixture>();
        public Dictionary<string, string> Localizations = new Dictionary<string, string>();
    }
    [MethodImpl(MethodImplOptions.NoInlining)] private static void CallbackFixture() { }
}

namespace ServerSync
{
    internal sealed class ConfigSync
    {
        public readonly string Name = "fixture.sync";
        private readonly ConfigFile config;
        public Exception Error;
        public ConfigSync(ConfigFile config) => this.config = config;
        public void Receive(ZPackage package) => RPC_FromServerConfigSync(null, package);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void RPC_FromServerConfigSync(ZRpc rpc, ZPackage package)
        {
            ReadConfigsFromPackage(package);
            if (Error != null) throw Error;
            config.Save();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private int ReadConfigsFromPackage(ZPackage package) => package.Size();
    }
}
