# Reading a loading profile

Under `[General]`, leave `ProfilingEnabled = true` for a report. Set `DetailedProfilingEnabled = true` to add diagnostics to the same log. The default is `false`. Setting `ProfilingEnabled = false` disables both levels of timing. Logging, translation caching, automatic config writes, timeout protection and optional config reload have independent settings. Restart after changes to General.

If a test build wrote `ProfilingMode`, an explicit valid `ProfilingEnabled` takes precedence. Otherwise `Off` disables timing and either `Basic` or `Detailed` enables profiling. Only `DetailedProfilingEnabled` opts into extra probes. Old `JsonReportEnabled` and `ObservationSeconds` entries are ignored.

## Boundaries

- **Start to Lobby** begins in the preloader patch callback. It excludes process creation and earlier bootstrap work. It ends when `FejdStartup.Start` returns. Intro playback and menu input can continue afterward.
- **Lobby to World** starts at `TransitionToMainScene`. A direct call to `LoadMainScene` starts a session only if none is running. Compare matching entry points. The total ends at the return of `Game.SpawnPlayer`.
- **Server Startup** ends at `ZNet.OnGenerationFinished`. Dedicated servers have no local player readiness check.
- **Detailed profiling** uses the same clock. On a client or local host, readiness is the first sample at or after spawn with both a local player and a heightmap at that position. Input, remote synchronization and delayed mod work may still be pending. The profiler samples for 10 seconds after successful spawn or dedicated server startup. It reports the longest gap between consecutive full frame samples, including waits and unrelated work. A stalled frame may end the observation late. Readiness must be observed within the window.

Logout, failure and a new connection can end a session early. Keep these outcomes separate from successful runs. The main report can be written a frame or more after the end timestamp. A reconnect can invalidate its callback breakdown. The detailed summary flags this as `detailsCurrent = false`.

## Overview

The header shows startup and the latest world entry. Each attempt remains in the log, including its role and any failure status. Dedicated servers show server startup only. Reopen the log if your viewer does not refresh the header.

Times use seconds. Stages are consecutive intervals between milestones. The five longest intervals of at least 0.01 seconds appear separately. Other covers the rest. Percentages use the unrounded session total and may not add to 100 after rounding. A positive share that would round to zero appears as <1%.

The mod rankings show up to ten entries per group. The minimum is 0.10 seconds in standard reports and 0.01 seconds in detailed reports. Initialization covers construction, Awake and OnEnable. Detailed profiling also times eligible declared Start methods. Mod callbacks cover measured synchronous Harmony callbacks on ObjectDB.Awake and ZNetScene.Awake. A missing entry can fall below the cutoff or outside these paths. Removing a mod will not necessarily save the displayed time.

## Update and asset timing

- **Plugin Update** covers synchronous, parameterless `void Update()` methods on registered BepInEx plugins from `ZoneSystem.Start` to the end of world loading. Scene components and later coroutine work are outside this scope.
- **AssetBundle.LoadAsset** times the outermost synchronous `LoadAsset(string, Type)` calls on the main thread during startup and world entry. The string-only and generic overloads use that same method. Counts include calls that throw. Async requests, bundle file reads outside this method and `LoadAllAssets` are outside its scope.
- The owner is the active measured Harmony callback, plugin construction or plugin Update. The owner identifies the calling scope and can include work performed by other code. Calls with no measured owner appear as `(unattributed)`. The profiler does not walk the stack for each request.
- **After ready** rankings cover only the extra server observation. For example, 6 seconds of asset loading inside an 8-second Update explains part of those 8 seconds. The durations overlap.
- **Update and asset hook setup and removal** (also **sync** for remote joins) measures the time spent installing and removing these probes. It excludes per-call overhead. Setup can affect stage times. The temporary hooks are removed on completion or cancellation. A five-minute limit from `ZoneSystem.Start` bounds the probes if world loading never completes. A missing method or hook conflict can leave gaps in the rankings.

## Detailed measurements

In both Debug and Release, `DetailedProfilingEnabled` adds full tables, selected reference probes and a bounded observation period. Standard reports show seconds to two decimal places and detailed reports show six. Display precision does not guarantee clock accuracy. Keep the mode fixed across comparisons.

Elapsed time includes waiting, JIT compilation, garbage collection and instrumentation. Do not sum nested rows or subtract setup costs to predict an uninstrumented run.

### Comparing startup

With `HarmonyBatchingEnabled` on, eligible registrations can take effect at the end of plugin initialization or plugin loading. On a supported Mono runtime, the first build can also be deferred for Unity instance methods and selected combat, RPC, tooltip and terminal callbacks. This requires an inlining guard and a call site that discards the replacement. New transpilers, IL manipulators, unpatch operations and callers that use the returned method still build immediately. Leave batching off if a plugin needs the new behavior during its own initialization. A failed synchronous replacement can also affect registrations pending on that method. The log reports these failures and batching stops.

The same switch enables startup member lookup tables. Only large tables queried repeatedly get a name index. With `ConfigWriteCoalescingEnabled` on, the client can skip BepInEx entry callbacks that only accept changes for another entry. External event handlers still run in subscription order. A change in the subscription list or a conflicting patch makes the dispatcher use the original list when the index cannot be verified. Explicit saves still run immediately.

Compare the same settings across launches. Use the queued, flushed and first-build counts to check which optimizations ran. Disable internal timing when measuring end-to-end times with an external timer.

### Comparing world loads

Keep `ModCallbackProfilingEnabled` the same across runs. It defaults to `true`. With profiling on, turning it off skips installing individual timing hooks for mods on `ObjectDB.Awake` and `ZNetScene.Awake`. The main stage timers, plugin initialization, Update and asset measurements remain available. Restart between runs so the first load pays the same setup costs.

Two experimental options default to `false` and apply only to a private solo host.

- `LocalTerrainAccelerationEnabled` uses a spatial grid for large lake searches. On a verified Valheim 1.0.32 build with at least four logical processors, it can use up to eight workers to generate the biome grid. A conflicting calculation patch or an unrecognized loop keeps the original pass.
- Eligible private worlds share one replaceable height and biome cache at `LoadTimeProfiler/cache/v1/biome-points.bin` under Valheim's local save directory. This defaults to Unity's persistent data directory and follows `-savedir`. A hit requires matching generator inputs, game and plugin identities, file length, checksum and sampled terrain. A miss recomputes the grid. When a mod patches biome index conversion, the cache stores the inputs to that conversion. Every conversion still runs in order on the loading thread using a temporary 16 MiB grid. The game always builds sectors and owns the result.
- `LocalSpawnAccelerationEnabled` can request an extra local zone on an idle update if all nearby zones have already been generated. It checks the saved logout position, active area and stable ground before allowing the game's normal spawn checks to run sooner. Game seconds reported for the wait differ from elapsed wall time. A patch on the zone creation path can disable the extra requests independently of the wait check.

The type lookup index covers the remainder of a successful spawn frame. Logout, a failed load or a new load ends the old scope. When comparing runs, record the world, character, installed mods, cache state and options along with the timings.

| Record | Meaning |
| --- | --- |
| `milestone` | Chronological elapsed time and time to the next milestone. When a single measured call fits the interval, execution and remaining time are shown separately. Empty cells mean unavailable. |
| `summary` | Outcome, total time, entry, role, configuration and failure timing. The total includes any measured setup inside its boundaries. |
| `logging` | Start and end log policies when they differ. |
| `pluginVersion` | Plugin GUIDs and versions at startup. |
| `workDropped` | Number of reports omitted after the session reached its group limit. |
| `lifecycle` | Inclusive time from prefix to finalizer, summed across calls. Nested phases overlap. |
| `harmony` | Successful main-thread wrapper builds during plugin loading. Rebuilds count every build after the first per method. Queued requests can be superseded by an immediate build before the final flush. |
| `harmonyBuild` | Up to 30 targets ranked by time spent rebuilding. Includes builds outside the assembly-wide PatchAll overload. |
| `connection` | Remote join milestones, sync probe coverage and time inside and outside observed ServerSync calls. |
| `configSync` | Main-thread receive time, package bytes, parsing and config saves by ServerSync name, assembly and phase. |
| `plugin` | Plugin construction, Awake and OnEnable during Chainloader. The profiler also records eligible declared Start methods. An iterator return measures creation only. |
| `chainloader` | Includes work outside plugin construction, such as loading, dependency checks, setup and config flushes. |
| `deepSetup` | Detailed callback setup duration, new and reused hooks, skips and failures. A second join in the same process can be cheaper. |
| `deepPlugin` | Synchronous callback time inside ObjectDB.Awake and ZNetScene.Awake during a join or dedicated startup. Subtracts other measured child callbacks on the same thread. A framework may still include its subscribers. |
| `work` | Completed operations grouped by reporter, operation, outcome and receipt phase. Includes count, first, maximum and total seconds. Divide total by count for the mean. |
| `observation` | Post-completion coverage, player/terrain readiness if observed, and frame gaps. Missing values mean unavailable. |

The profiler temporarily measures `Harmony.PatchAll(Assembly)` during plugin loading, grouped by Harmony owner ID. This covers calls that reach this overload. Setup and registration are also inside broader timings. It does not enumerate every method in every plugin.

After Chainloader, the profiler attempts to time a small set of named synchronous methods in BossRules, CreatureManager, DataForge, DropNSpawn, HarnessPrefabs, LevelNStat and YouAreNotWorthy. See [ReferenceProbes.cs](ReferenceProbes.cs) for the exact targets. Missing or incompatible targets are skipped. These optional hooks remain installed for the process so reconnects can reuse them. Outside a session they collect no samples. A missing row can mean no call, an earlier call before hook installation, an unsupported build or work outside the observation window.

DropNSpawn's `ShouldSkipAutoUpdate` result measures the reference reuse decision only. A false result can have several causes. Network payload, asset bundle and media caches have independent state. Never infer a cache hit from the presence of YAML, a short duration or a second launch alone.

## Remote joins

Start with **Stages** as usual. For a remote join, **ServerSync receive** ranks synchronous work by config name. The full `configSync` table includes small calls too. **World initialization** ranks `ObjectDB.UpdateRegisters`, `WorldGenerator.Initialize` and minimap generation, loading and texture reads. See `lifecycle` for all observed calls and counts. These times can overlap each other and PeerInfo.

- `connection` timestamps are offsets from the start of Lobby to World. Look for OnNewConnection, client handshake, SendPeerInfo, the first and last receive, PeerInfo entry and return, and RequestRespawn. Missing boundaries are omitted. The interval between the first and last receive includes gaps.
- **Before** runs from OnNewConnection to PeerInfo entry. **Inside** covers the PeerInfo call itself. **After** runs from its return to RequestRespawn. `beforeSyncSeconds`, `insideSyncSeconds` and `afterSyncSeconds` count observed receive time in each window without double-counting nested receives. **Other** is the remainder, not a network latency measurement. It can include server work, password entry, unrelated RPCs, loading, frame waits and unobserved sync.
- Each `configSync` row uses the phase at call entry. Receives after RequestRespawn are separate. Packets are calls, including fragments, not completed configs. Bytes are incoming ZPackage sizes, not decoded sizes or total traffic. `receiveSeconds` includes callbacks, parsing and saves. `parseSeconds` covers ReadConfigsFromPackage; `saveSeconds` covers synchronous ConfigFile.Save calls inside the receiver, not guaranteed disk writes. Exceptions count only errors escaping the receiver. No config values, passwords or packet contents are recorded by these probes.
- At ClientConnect the profiler looks for loaded copies of ServerSync.ConfigSync with a matching RPC_FromServerConfigSync signature. Check hook counts, skips and errors before comparing. Blank parse/save fields mean the hook was unavailable. `syncSetupSeconds` is already part of hook setup time. Server send queues, custom RPCs, worker threads and deferred callbacks are outside this measurement. Hosts do not produce the remote join tables.

## Comparing runs

Each process writes one UTF-8 .log file. The reader accepts format 2 and earlier format 1 text reports. It groups records by file and session heading. Observations and work can arrive before or after the main report. Detailed tables are tab-separated. Backslash, tab, carriage return and newline are escaped inside their cells.

Default output includes TotalSeconds and compatible millisecond columns. For an upper bound, TotalBelowSeconds, BelowSeconds or ShareBelowPercent holds the bound and the exact value is empty. Use -Section stages or -Section rankings for the displayed lists. Raw detail sections keep the source units (seconds in format 2, milliseconds in format 1).

Run these examples from the repository root. Review plugin names and paths before sharing exports.

~~~powershell
$logs = 'C:\path\to\LoadTimeProfiler\*.log'
./tools/Read-LoadProfiles.ps1 $logs | Export-Csv runs.csv -NoTypeInformation -Encoding UTF8
./tools/Read-LoadProfiles.ps1 $logs -Section stages | Export-Csv stages.csv -NoTypeInformation -Encoding UTF8
./tools/Read-LoadProfiles.ps1 $logs -Section rankings | Export-Csv mods.csv -NoTypeInformation -Encoding UTF8
./tools/Read-LoadProfiles.ps1 $logs -Section connection
./tools/Read-LoadProfiles.ps1 $logs -Section configSync | Sort-Object receiveSeconds -Descending
~~~

Keep the world, role, entry, mod versions, logging and accelerator settings matched. Record reference regeneration, reuse and invalidation separately. Use private copies of saves and config when testing. Alternate variants, repeat each condition at least three times, and report the median and range. Use the same external clock for runs with timing disabled and runs without the patcher. A profiler's own total cannot measure its full cost.

## Optional work reporting

The optional work reporting API accepts measurements only during a detailed session. In standard mode or with profiling off, `CurrentSession` returns zero and `Record` returns false. API durations remain in milliseconds. Other mods can provide their own cache or generation measurements without a required dependency. Look up the already loaded patcher assembly once and cache delegates to the public static members of `LoadTimeProfiler.WorkTiming`. Skip reporting if either signature is unavailable. Do not load another copy of the patcher.

```csharp
// readSession is Func<long> bound to the CurrentSession getter.
// record is Func<long, string, string, double, string, bool> bound to Record.
long token = readSession();
long start = token == 0 ? 0 : Stopwatch.GetTimestamp();
bool reused = RefreshReference();
if (token != 0)
    record(token, pluginGuid, "reference", (Stopwatch.GetTimestamp() - start) * 1000d
        / Stopwatch.Frequency, reused ? "reused" : "generated");
```

Capture the token when work starts. A zero or expired token cannot submit samples. For a coroutine, report each active slice separately if you want to exclude waits. The phase describes when the report arrived. Use stable operation names and outcomes such as `hit`, `invalidated`, `unchanged` or `failed`. Keep player data, credentials and file contents out of labels. The collector rejects control characters, labels over 128 characters, invalid durations and new groups beyond 512 per session. A rejected measurement must never change the operation itself.
