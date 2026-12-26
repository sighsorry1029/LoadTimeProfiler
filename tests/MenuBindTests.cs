using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;

internal static class MenuBindTests
{
    private const BindingFlags Any = BindingFlags.Static | BindingFlags.NonPublic;

    internal static void Run()
    {
        var product = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "LoadTimeProfiler");
        var accel = product.GetType("LoadTimeProfiler.StartupAcceleration", true);
        var patcher = product.GetType("LoadTimeProfiler.LoadTimeProfilerPatcher", true);
        MethodInfo Method(string name) => accel.GetMethod(name, Any);
        object Invoke(string name, params object[] args) => Method(name).Invoke(null, args);
        ConfigFile FileFor(string name) => new ConfigFile(Path.Combine(Paths.ConfigPath, "menu-" + name + ".cfg"), false);
        bool Begin(params ConfigFile[] files) => (bool)Invoke("BeginMenuWrites", (object)files);
        void End() => Invoke("MenuFinalizer", true);
        void Set(string name, bool value) => patcher.GetField("<" + name + ">k__BackingField", Any).SetValue(null, value);
        var hooks = new Harmony("ltp.tests.menu-binds");
        var save = typeof(ConfigFile).GetMethod(nameof(ConfigFile.Save));
        var reload = typeof(ConfigFile).GetMethod(nameof(ConfigFile.Reload));
        Invoke("EndChainloader");
        Check((bool)Invoke("InstallConfigHooks"), "BepInEx save hooks unavailable");
        Set("ConfigWriteCoalescingEnabled", true);
        Set("ProfilingEnabled", false);
        try
        {
            hooks.Patch(reload, prefix: new HarmonyMethod(Method("BeforeReload")));
            product.GetType("LoadTimeProfiler.ConfigListenerIndex", true).GetMethod("Begin", Any).Invoke(null, null);
            ConfigFile plugin = FileFor("plugin");
            Check(Begin(plugin), "Unable to enter first client menu");
            Check(!Begin(plugin), "A nested menu replaced the outer scope");
            for (int n = 0; n < 136; ++n)
                plugin.Bind("Skills", "Option " + n, true, "definition");
            Check(!File.Exists(plugin.ConfigFilePath), "A Bind or its constructor wrote to disk");
            Invoke("MenuFinalizer", false);
            Check(!File.Exists(plugin.ConfigFilePath), "Nested exit wrote the outer file");
            ConfigFile other = FileFor("other");
            other.Bind("Test", "Transient", 1, "");
            Check(File.Exists(other.ConfigFilePath), "An unregistered config was deferred");
            End();
            Check(File.ReadAllText(plugin.ConfigFilePath).Contains("Option 135 = true"), "Final menu write missing");
            plugin.Bind("Test", "Later", 5, "");
            Check(File.ReadAllText(plugin.ConfigFilePath).Contains("Later = 5"), "Menu deferral leaked into runtime");

            ConfigFile manual = FileFor("manual");
            Check(Begin(manual), "Manual scope unavailable");
            var value = manual.Bind("Settings", "Value", 3, "");
            manual.Save();
            Check(File.ReadAllText(manual.ConfigFilePath).Contains("Value = 3"), "Explicit save was deferred");
            value.Value = 8;
            Check(File.ReadAllText(manual.ConfigFilePath).Contains("Value = 8"), "Ordinary setter was deferred");
            manual.Bind("Settings", "Second", 4, "");
            manual.Reload();
            Check(File.ReadAllText(manual.ConfigFilePath).Contains("Second = 4"), "Reload read stale data");
            File.AppendAllText(manual.ConfigFilePath, "\n# no second write\n");
            End();
            Check(File.ReadAllText(manual.ConfigFilePath).Contains("# no second write"), "Flush rewrote a persisted file");

            Check(Begin(manual), "External-edit scope unavailable");
            manual.Bind("Settings", "Third", true, "");
            File.WriteAllText(manual.ConfigFilePath, "[Settings]\nValue = 12\nThird = false\n");
            manual.Reload();
            End();
            Check(value.Value == 12, "Reload overwrote an intervening edit");

            ConfigFile nested = FileFor("nested");
            Check(Begin(nested), "Callback scope unavailable");
            var first = nested.Bind("Settings", "First", 1, "");
            bool savedInsideBind = false;
            nested.SettingChanged += (_, args) =>
            {
                if (args.ChangedSetting.Definition.Key != "Second") return;
                nested.Save();
                savedInsideBind = File.Exists(nested.ConfigFilePath);
                first.Value = 99;
            };
            nested.Bind("Settings", "Second", 2, "");
            Check(savedInsideBind, "A save from a Bind callback was deferred");
            Check(File.ReadAllText(nested.ConfigFilePath).Contains("First = 99"), "A callback setter inherited Bind deferral");
            End();
            Check(File.ReadAllText(nested.ConfigFilePath).Contains("Second = 2"), "Outer Bind did not flush after a callback save");

            ConfigFile workerFile = FileFor("worker");
            ConfigFile memory = FileFor("disabled");
            memory.SaveOnConfigSet = false;
            Check(Begin(workerFile, memory), "Worker scope unavailable");
            memory.Bind("Server", "Memory", 2, "");
            Exception error = null;
            var worker = new Thread(() =>
            {
                try { workerFile.Bind("Test", "Worker", true, ""); }
                catch (Exception ex) { error = ex; }
            });
            worker.Start();
            worker.Join();
            if (error != null) throw error;
            Check(File.Exists(workerFile.ConfigFilePath), "Worker write was deferred");
            workerFile.Bind("Test", "BeforeAbort", 7, "");
            Invoke("AbortStartupScope");
            End();
            Check(File.ReadAllText(workerFile.ConfigFilePath).Contains("BeforeAbort = 7"), "Abort lost pending changes");
            Check(!File.Exists(memory.ConfigFilePath) && !memory.SaveOnConfigSet, "SaveOnConfigSet=false was ignored");
            Set("IsDedicatedServer", true);
            Check(!Begin(workerFile), "Client-only menu window enabled on a dedicated server");
            Set("IsDedicatedServer", false);
            Set("ConfigWriteCoalescingEnabled", false);
            Check(!Begin(workerFile), "Disabled option was ignored");
            Set("ConfigWriteCoalescingEnabled", true);
            ConfigFile foreign = FileFor("foreign");
            Check(Begin(foreign), "Foreign owner fixture failed");
            hooks.Patch(save, prefix: new HarmonyMethod(typeof(MenuBindTests), nameof(Observe)));
            foreign.Bind("Test", "Any", 42, "");
            Check(File.Exists(foreign.ConfigFilePath), "Foreign Harmony save owner was bypassed");
        }
        finally
        {
            End();
            hooks.UnpatchSelf();
            Set("ConfigWriteCoalescingEnabled", true);
            Set("ProfilingEnabled", true);
            Set("IsDedicatedServer", false);
            accel.GetField("_configCompatibilityBypassed", Any).SetValue(null, false);
        }
    }

    private static void Observe() { }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
