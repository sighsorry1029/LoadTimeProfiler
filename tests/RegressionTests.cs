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
        Run("plugin Start instrumentation is installed once", StartInstrumentation);
        Run("unrelated lifecycle exit preserves deep scope", UnrelatedLifecycle);
        Run("nested deep scope preserves outer callback", NestedDeepScope);
        Run("recursive deep scope preserves outer callback", () => AssertNestedScope(DeepTarget));
        Run("mismatched tracked exit still clears corrupt scope", MismatchedDeepScope);
        Run("direct entry, duplicate entry, failure and retry", EntryBoundaries);
        Run("second units and display precision", TimingUnits);
        Run("bounded rankings and latest totals preserve earlier reports", HeaderAndRanking);
        Run("tabular reports and stale work", WorkReports);
        Run("temporary PatchAll timing preserves other owners", PatchAllTiming);
        Run("single log retention leaves old sidecars untouched", Retention);
        Run("disk log backup skips missing, empty, disabled and append-only logs", BackupDiskSettings);
        Run("disk log backup keeps 20 complete copies in the BepInEx root and preserves other logs", BackupRetention);
        Run("plugin initialization counts postfix and finalizer only once", InitializationOnce);
        Run("LocalizeKey exact supported identities", SupportedIdentities);
        Run("LocalizeKey replay, language isolation and invalidation", LocalizeKeyReplay);
        Run("LocalizeKey stale capture and alias bypass", LocalizeKeyMutation);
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

    private static void TimingUnits()
    {
        string Format(double ms) => (string)Call("ProfileRows", "Time", ms);
        Check(Format(0.875d) == "0.000875 s", "unexpected sub-centisecond display");
        Check(Format(64567.89d) == "64.567890 s", "duration switched units");
    }

    private static void HeaderAndRanking()
    {
        Feature("IsDedicatedServer", false);
        Call("ProfilerLog", "Initialize");
        string log = (string)T("ProfilerLog").GetProperty("FilePath", Any).GetValue(null);
        try
        {
            object startup = Enum.Parse(T("ProfileSession"), "Startup");
            object connection = Enum.Parse(T("ProfileSession"), "Connection");
            Call("ProfilerLog", "UpdateTotal", startup, 1, "42.23 s");
            Call("ProfilerLog", "UpdateTotal", connection, 1, "1500.00 s");
            object rows = Create(T("ProfileRows"), connection, 1);
            var samples = Enumerable.Range(1, 12).Select(i => ("plugin-" + i.ToString("D2"), 100d * i)).ToArray();
            Invoke(rows, "Ranking", "Ranking fixture", samples);
            Invoke(rows, "Ranking", "Boundary fixture", new[] { ("included", 10d), ("tiny", 9.999d) });
            Invoke(rows, "Line", "Unicode fixture \uD55C\uAE00");
            Invoke(rows, "Write");
            Call("ProfilerLog", "UpdateTotal", connection, 3, "1.00 s");
            Call("ProfilerLog", "UpdateTotal", connection, 2, "stale");
            Call("ProfilerLog", "WriteLine", "append fixture");
        }
        finally { Call("ProfilerLog", "DisposeWriter"); }
        string[] lines = File.ReadAllLines(log);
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
        Call("LifecyclePatches", "Enter", transition, Array.Empty<object>());
        int retry = ActiveConnection();
        Call("LifecyclePatches", "Exit", transition, null);
        Call("LifecyclePatches", "Enter", direct, Array.Empty<object>());
        Check(retry != 0 && retry != first && ActiveConnection() == retry, "transition was restarted by LoadMainScene");
        Call("LifecyclePatches", "Exit", direct, null);
        Call("TimelineProfiler", "CancelConnection", "done");
        Feature("ProfilingEnabled", false);
        Call("LifecyclePatches", "Enter", direct, Array.Empty<object>());
        Check(ActiveConnection() == 0, "Off started a session");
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
