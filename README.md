# LoadTimeProfiler

This is the `codex/detailed-profiling` development build. Use `main` for everyday reports. Install only one patcher at a time.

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

Each numbered section starts with the elapsed time in seconds and your role. Reconnecting adds another section to the same file. The header shows the latest completed attempt.

- **Stages** shows the five longest stretches of loading and their share of the total. Other includes the remaining time. A stage can include waiting.
- **Plugin initialization** covers plugin creation, including Awake and OnEnable. **Mod callbacks** covers selected Harmony callbacks on ObjectDB.Awake and ZNetScene.Awake.
- **Plugin Update** shows work done by BepInEx plugins during world loading. **AssetBundle.LoadAsset** shows synchronous load time and call counts. Loads outside a measured plugin scope appear as `(unattributed)`.
- **ServerSync receive** shows which mods spend time handling configuration packets during a remote join. **World initialization** shows world generation and minimap work. See [PeerInfo timings](MEASUREMENTS.md#remote-joins) for the full breakdown.
- **After server ready** shows the next three frames separately. On an existing world, a plugin can stall the server after the startup timer ends.

Each ranking shows up to ten entries of at least 0.01 seconds each. An asset load can already be included in a plugin's time. Adding the rankings to each other or to the stages would double count work.

Both Debug and Release include per-call details, plugin Start and reference timings, and a 10-second observation after loading. See [Reading a loading profile](MEASUREMENTS.md).

## Settings

Edit `BepInEx/config/sighsorry.LoadTimeProfiler.cfg`. Changes under `[General]` take effect after restarting the game or server.

- **Profiling.** Leave `ProfilingEnabled = true` to measure startup and world entry. For a lighter first load, set `ModCallbackProfilingEnabled = false` to skip individual mod callback timings. Set `ProfilingEnabled = false` to stop all timing while keeping the other features available.
- **Reports.** Each process writes one text log. The optional PowerShell reader exports totals, stages and mod rankings to CSV. Debug and Release both write the same detailed report.
- **BepInEx log backups.** On startup, each client, host, or dedicated server keeps up to 20 previous logs named `LogOutput_LTP_yyyy-MM-dd_HH-mm-ss.log` beside `BepInEx/LogOutput.log`. Set `LogOutputBackupEnabled = false` locally to stop new backups and keep existing ones. Backups require BepInEx disk logging with `AppendLog = false`.
- **Startup.** Translation caching and batching of automatic config writes are on by default. Batching covers plugin loading and the first menu setup on clients. Explicit saves still run immediately.
- **Type lookup.** `TypeLookupCacheEnabled` indexes type names during startup and world entry. It defaults to `true` and releases the index when loading ends.
- **Experimental options.** These are off by default. Restart after changing them.
  - `HarmonyBatchingEnabled` groups repeated Harmony builds and speeds up member lookups while plugins load. Leave it off if a mod needs its patches to run during initialization.
  - `ObjectNameCacheEnabled` reuses GameObject names within individual loading calls such as item registration and player spawning.
  - `LocalSpawnAccelerationEnabled` loads existing zones around your logout point sooner when you return alone. The area and ground still have to be ready. Multiplayer, deaths and bed spawns keep the usual wait.
  - `LocalTerrainAccelerationEnabled` speeds up lake searches and biome calculations in private solo worlds. Profiles that use the same local save folder share one cache for the last world. On Windows it defaults to `%USERPROFILE%\AppData\LocalLow\IronGate\Valheim\LoadTimeProfiler\cache\v1\biome-points.bin`. Delete this file while the game is closed to rebuild it on the next visit.
- **Connection timeouts.** `TimeoutProtectionSeconds` sets a local minimum of 120 seconds by default for supported connections and mod send queues. Set it to `0` to disable it. Configure each endpoint where you want protection.
- **Server config edits.** Set `ConfigAutoReloadEnabled = true` and restart once. After that, saving another mod's registered BepInEx cfg file reloads its values locally. Each mod determines which changes take effect during play.
- **Mod logging.** Set `LogFilteringEnabled = false` and restart to leave logging to BepInEx and other installed mods. This skips the filter patches, automatic listing and per-mod checkboxes. Saved rules remain available when you turn filtering back on.

With filtering enabled (the default), clients and dedicated servers list loaded plugins under `[Logging.Mods]`, sorted by GUID. The section starts with a guide to all four groups. Each `# Mod:` comment shows the display name. Existing rules stay in the file even if a plugin is absent. New plugins allow `Errors, Warnings` by default.

To troubleshoot a mod, edit its line and save. For example, replace the sample GUID below with the exact GUID already in your file.

~~~ini
[Logging.Mods]
# Mod: Example Mod
author.ExampleMod = Errors, Warnings, Information, Debug
~~~

While filtering is enabled, use any combination of these groups, or `None` to silence that plugin's default BepInEx logger. Changes apply locally to subsequent messages, even with profiling and automatic config reload disabled. Restart to capture startup messages again. Unity logs and messages from separate, unattributed loggers pass through.

## Compatibility

With **sighsorry.ConfigManager**, you can change settings in game and select log levels for each mod under **Logging - Mods**. LoadTimeProfiler automatically turns off its log filter when **ShutUp** or **QuietLogs** is loaded. It turns off automatic reloading of other mods' configs when **ConfigWatcher** is loaded.

If you use any of these mods, set the following under `[General]` and restart so that each feature runs once.

| Installed mod | LoadTimeProfiler setting |
| --- | --- |
| StartupAccelerator | `LocalizationCacheEnabled = false` and `ConfigWriteCoalescingEnabled = false` |
| LocalizationCache | `LocalizationCacheEnabled = false` |
| TimeoutLimit | `TimeoutProtectionSeconds = 0` |

[Measurement details and CSV export](https://github.com/sighsorry1029/LoadTimeProfiler/blob/main/MEASUREMENTS.md) · [GitHub repository](https://github.com/sighsorry1029/LoadTimeProfiler)
