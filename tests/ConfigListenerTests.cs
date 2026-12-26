using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using BepInEx.Configuration;
using HarmonyLib;

namespace LoadTimeProfiler;

internal static class LoadTimeProfilerPatcher
{
    internal const string ModGUID = "tests.loadtimeprofiler";
    internal static void LogWarning(string text) => Console.WriteLine("WARNING " + text);
    internal static void LogInfo(string text) => Console.WriteLine(text);
}

internal static class ConfigListenerTests
{
    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, request) =>
        {
            foreach (var path in args.Take(2))
            {
                var file = Path.Combine(path, new AssemblyName(request.Name).Name + ".dll");
                if (File.Exists(file)) return Assembly.LoadFrom(file);
            }
            return null;
        };
        try { Run(args[2]); return 0; }
        catch (Exception ex) { Console.WriteLine(ex); return 1; }
    }

    private static int _tests;
    private static void Check(bool test, string message)
    {
        if (!test) throw new Exception(message);
        _tests++;
    }

    private static void Observe() { }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string root)
    {
        var config = Directory.CreateDirectory(Path.Combine(root, "config")).FullName;
        var paths = typeof(BepInEx.Paths);
        AccessTools.Property(paths, "ConfigPath").SetValue(null, config);
        AccessTools.Property(paths, "BepInExRootPath").SetValue(null, root);
        AccessTools.Property(paths, "BepInExConfigPath").SetValue(null, Path.Combine(config, "BepInEx.cfg"));
        var index = typeof(ConfigListenerIndex);
        var dispatch = AccessTools.DeclaredMethod(typeof(ConfigFile), "OnSettingChanged");
        var add = typeof(ConfigFile).GetEvent(nameof(ConfigFile.SettingChanged)).GetAddMethod();
        var foreign = new Harmony("tests.listener.foreign");
        var prefix = new HarmonyMethod(typeof(ConfigListenerTests), nameof(Observe));
        object? Scope() => AccessTools.Field(index, "_scope").GetValue(null);
        long Skipped() => (long)AccessTools.Field(Scope()!.GetType(), "Skipped").GetValue(Scope());
        bool Installed(MethodInfo target) => Harmony.GetPatchInfo(target)?.Transpilers.Any(p => p.PatchMethod.DeclaringType == index) == true;

        try
        {
            ConfigListenerIndex.Begin();
            ConfigListenerIndex.Begin();
            Check(Scope() != null && Installed(add) && Installed(dispatch), "hooks not installed");
            var actual = Scenario(config, "indexed");
            Check(Skipped() > 0, "No listeners were skipped");
            var dense = new ConfigFile(Path.Combine(config, "dense.cfg"), false) { SaveOnConfigSet = false };
            int delivered = 0;
            var entries = new List<ConfigEntry<int>>();
            for (int i = 0; i < 384; ++i)
            {
                var value = dense.Bind("Items", "Item" + i, 1);
                value.SettingChanged += (_, _) => ++delivered;
                entries.Add(value);
            }
            long prior = Skipped();
            foreach (var item in entries) ++item.Value;
            Check(delivered == entries.Count && Skipped() - prior == entries.Count * (entries.Count - 1),
                "long subscription chain dispatched more than the matching listener");
            var file = new ConfigFile(Path.Combine(config, "late.cfg"), false) { SaveOnConfigSet = false };
            var first = file.Bind("A", "One", 1);
            file.Bind("A", "Two", "test");
            int changes = 0;
            first.SettingChanged += (_, _) => ++changes;
            long initial = Skipped();
            var thread = new Thread(() => first.Value++);
            thread.Start();
            thread.Join();
            Check(Skipped() == initial && changes == 1, "wrong-thread change");
            first.Value++;
            Check(Skipped() > initial && changes == 2, "owner thread did not resume");
            thread = new Thread(() => file.SettingChanged += (_, _) => changes += 10);
            thread.Start();
            thread.Join();
            initial = Skipped();
            first.Value++;
            Check(Skipped() == initial && changes == 13, "stale snapshot after foreign registration");
            file.Bind("A", "Three", false);
            initial = Skipped();
            first.Value++;
            Check(Skipped() > initial, "new subscription did not reindex the file");

            foreign.Patch(dispatch, prefix: prefix);
            initial = Skipped();
            first.Value++;
            Check(Skipped() == initial, "conflicting dispatch was optimized");
            ConfigListenerIndex.End();
            ConfigListenerIndex.End();
            Check(Scope() == null && !Installed(add) && !Installed(dispatch), "hooks leaked");
            Check(Harmony.GetPatchInfo(dispatch).Owners.Contains(foreign.Id), "foreign hook removed");
            ConfigListenerIndex.Begin();
            Check(Scope() == null, "initial foreign patch ignored");
            foreign.UnpatchSelf();
            foreign.Patch(add, prefix: prefix);
            ConfigListenerIndex.Begin();
            Check(Scope() == null, "initial foreign event accessor patch ignored");
            foreign.UnpatchSelf();

            int before = changes;
            first.Value++;
            Check(changes == before + 11, "callbacks lost after teardown");
            var expected = Scenario(config, "native");
            Check(actual.SequenceEqual(expected), "callback sequence differs\n" + string.Join(",", actual) + "\n" + string.Join(",", expected));
            Check(File.ReadAllText(Path.Combine(config, "indexed.cfg")) == File.ReadAllText(Path.Combine(config, "native.cfg")), "saved files differ");
            Console.WriteLine("Config listener tests passed: " + _tests);
        }
        finally
        {
            ConfigListenerIndex.End();
            foreign.UnpatchSelf();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<string> Scenario(string config, string label)
    {
        var file = new ConfigFile(Path.Combine(config, label + ".cfg"), false) { SaveOnConfigSet = false };
        var observed = new List<string>();
        void Record(string who, object sender, SettingChangedEventArgs args) =>
            observed.Add(who + "/" + args.ChangedSetting.Definition.Key + "/" + sender.GetType().Name);
        file.SettingChanged += (sender, args) => Record("before", sender, args);
        var a = file.Bind("General", "a", 1);
        a.SettingChanged += (sender, args) => Record("a", sender, (SettingChangedEventArgs)args);
        EventHandler<SettingChangedEventArgs> middle = (sender, args) => Record("middle", sender, args);
        file.SettingChanged += middle;
        var b = file.Bind("General", "b", "test");
        b.SettingChanged += (sender, args) => Record("b", sender, (SettingChangedEventArgs)args);
        var c = file.Bind("General", "c", false);
        file.SettingChanged += (sender, args) => Record("after", sender, args);
        file.SettingChanged += middle + middle;
        a.Value++;
        b.Value = "new";
        file.SettingChanged -= middle;
        a.Value++;
        file.SettingChanged += middle;
        var subscriptions = (Delegate)AccessTools.Field(typeof(ConfigFile), "SettingChanged").GetValue(file);
        var forward = (EventHandler<SettingChangedEventArgs>)subscriptions.GetInvocationList().First(h => ReferenceEquals(h.Target, a));
        file.SettingChanged += forward;
        a.Value++;
        file.SettingChanged -= forward;
        file.SettingChanged += (_, _) => throw new Exception("intentional listener failure");
        file.SettingChanged += (sender, args) => Record("survived", sender, args);
        bool nested = false;
        file.SettingChanged += (_, args) =>
        {
            if (!nested && ReferenceEquals(args.ChangedSetting, c))
            {
                nested = true;
                file.SettingChanged -= middle;
                file.SettingChanged += (sender, item) => Record("added", sender, item);
                a.Value++;
            }
        };
        c.Value = true;
        Check(observed.Any(line => line.StartsWith("survived/c/")) && observed.Any(line => line.StartsWith("added/a/")), "reentrant listener failed");
        file.SaveOnConfigSet = true;
        a.Value++;
        file.Reload();
        return observed;
    }
}
