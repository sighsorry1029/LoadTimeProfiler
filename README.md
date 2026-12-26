# LoadTimeProfiler

Find out which mods slow down startup and world loading. LoadTimeProfiler records timings automatically and can shorten the wait, especially when you return to a solo world.

## Read your first report

1. Install with your mod manager on each client, host or dedicated server you want to measure. For manual installs, put `LoadTimeProfiler.dll` in `BepInEx/patchers/`.
2. Join a world or start your dedicated server.
3. Open the newest log in **`BepInEx/config/LoadTimeProfiler/`**. LoadTimeProfiler keeps the last 20 logs.

Start with **Stages** to find the longest waits. Check the rankings below for slow plugins and asset loads. These times can overlap, so don't add them together.

Your wait can extend past the end of a report. In one local test with 80 plugins and Fast Asset Bundle Loader, a separate timer recorded these milestones.

| Report | Where the report ends | What happened next |
| --- | --- | --- |
| Start to Lobby | Menu initialized 56 seconds after launch | Menu stable at 58 seconds |
| Lobby to World | Character spawned 26 seconds into loading | Feet on the ground at 27 seconds |

On dedicated servers, **Server Startup** ends when world generation finishes.

## Settings

Edit `BepInEx/config/sighsorry.LoadTimeProfiler.cfg`. Restart the game or server after changing `[General]`.

- **Profiling** defaults to `Standard`. Choose `Detailed` for more per-mod timings and a 10-second follow-up after loading. Choose `Off` to stop timing.
- **Loading optimizations** group Harmony patches and reuse object names. In private solo worlds, they also cache terrain data and can speed up spawning at your logout point. New configs enable all four. Existing selections, including `None`, stay unchanged.
- **Mod logging** defaults to errors and warnings. Edit a mod's line under `[Logging.Mods]` and save to change its log levels immediately. This affects only the mod's default BepInEx logger.
- **Log backups** keep up to 20 copies beside `BepInEx/LogOutput.log` when disk logging is on and `AppendLog = false`.
- **Timeout protection** gives supported connections and send queues at least 120 seconds by default.
- **Live config edits** let you reload other mods' settings by saving their cfg files on the server. Set `ConfigAutoReloadEnabled = true` and restart once. Each mod decides which changes apply during play.

## Compatibility

With **sighsorry.ConfigManager**, you can edit settings in game and choose log levels under **Logging - Mods**.

If a mod needs its patches to take effect during startup, turn off `HarmonyBatching` under `ExperimentalOptimizations`.

| Detected mod | LoadTimeProfiler automatically skips |
| --- | --- |
| StartupAccelerator | Translation caching, config write batching and Harmony batching |
| LocalizationCache | Translation caching |
| TimeoutLimit | Timeout protection |
| ConfigWatcher | Reloading other mods' cfg files |
| ShutUp or QuietLogs | Per-mod log filtering |

[Compare reports and export CSV](https://github.com/sighsorry1029/LoadTimeProfiler/blob/main/MEASUREMENTS.md#comparing-runs) · [Six startup tests with different loading mods](https://github.com/sighsorry1029/Fast-Assetbundle-Loader#loading-times-on-my-modpack)
