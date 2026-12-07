# LoadTimeProfiler

This is the `codex/detailed-profiling` development branch. Both Debug and Release collect extra timings when profiling is enabled. Use `main` for everyday loading reports. Install only one build at a time.

Find out which mods take the most time to start and where the wait happens when you join a world. LoadTimeProfiler records timings automatically on clients, hosts, and dedicated servers.

## Get started

1. Install LoadTimeProfiler with your mod manager on each client or server you want to measure. For a manual install, place `LoadTimeProfiler.dll` in `BepInEx/patchers/`.
2. Start Valheim and enter a world, or start your dedicated server.
3. Open the newest log in `BepInEx/config/LoadTimeProfiler/`. LoadTimeProfiler keeps the last 20 logs.

| Report | What it measures |
| --- | --- |
| Start to Lobby | From the patcher's startup callback to the end of `FejdStartup.Start`. The intro can still be playing when the timer stops. |
| Lobby to World | From the start of the world transition until the local player spawns. |
| Server Startup | From the patcher's startup callback until world generation finishes on the dedicated server. |

The top of the log shows startup time and the latest world entry in seconds. Each attempt has its own numbered section below. A dash means the measurement has not finished.

- **Stages** shows the five longest stretches of loading and their share of the total. Other includes the remaining time. A stage can include waiting.
- **Plugin initialization** and **Plugin Start** show the slowest measured plugin calls. **Mod callbacks** covers callbacks on ObjectDB.Awake and ZNetScene.Awake. Each list shows up to ten entries that took at least 0.01 seconds.
- Mod timings overlap stages. Adding them to the stage totals would count some time twice.

## Settings

Edit `BepInEx/config/sighsorry.LoadTimeProfiler.cfg`. Changes under `[General]` take effect after restarting the game or server.

- **Profiling.** Leave `ProfilingEnabled = true` to measure startup, world entry, plugin initialization and selected Harmony callbacks. Timing hooks can add loading time. Set it to `false` to stop profiling while keeping the other features available.
- **Reports.** Each process writes one text log. The optional PowerShell reader exports totals, stages and mod rankings to CSV. The additional tables on this branch include selected reference generation, patch registration and ten seconds of observation.
- **Startup.** Translation caching and batching of automatic config writes are on by default.
- **Connection timeouts.** `TimeoutProtectionSeconds` sets a local minimum of 120 seconds by default for supported connections and mod send queues. Set it to `0` to disable it. Configure each endpoint where you want protection.
- **Server config edits.** Set `ConfigAutoReloadEnabled = true` and restart once. After that, saving another mod's registered BepInEx cfg file reloads its values locally. Each mod determines which changes take effect during play.
- **Mod logging.** Rules under `[Logging.Mods]` take effect when you save. By default, each mod's standard BepInEx logger shows fatal errors, errors, and warnings. To troubleshoot one mod, set its GUID entry to `Errors, Warnings, Information, Debug`. Unity logs and messages from separate custom loggers pass through.

## Compatibility

With **sighsorry.ConfigManager**, you can change settings in game and select log levels for each mod under **Logging - Mods**. LoadTimeProfiler automatically turns off its log filter when **ShutUp** or **QuietLogs** is loaded. It turns off automatic reloading of other mods' configs when **ConfigWatcher** is loaded.

If you use any of these mods, set the following under `[General]` and restart so that each feature runs once.

| Installed mod | LoadTimeProfiler setting |
| --- | --- |
| StartupAccelerator | `LocalizationCacheEnabled = false` and `ConfigWriteCoalescingEnabled = false` |
| LocalizationCache | `LocalizationCacheEnabled = false` |
| TimeoutLimit | `TimeoutProtectionSeconds = 0` |

[Measurement details and optional mod integration](https://github.com/sighsorry1029/LoadTimeProfiler/blob/codex/detailed-profiling/MEASUREMENTS.md) · [GitHub repository](https://github.com/sighsorry1029/LoadTimeProfiler)
