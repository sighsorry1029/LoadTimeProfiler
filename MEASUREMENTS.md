# Reading a loading profile

Set `ProfilingEnabled = true` (the default) under `[General]` to collect a report. Set it to `false` to disable timing. Logging, translation caching, automatic config writes, timeout protection and optional config reload have independent settings. Restart after changes to General.

If a test build wrote `ProfilingMode`, an explicit valid `ProfilingEnabled` takes precedence. Otherwise `Off` disables timing and either `Basic` or `Detailed` enables profiling. Old `JsonReportEnabled` and `ObservationSeconds` entries are ignored. You can remove those three old keys after setting the switch.

## Boundaries

- **Start to Lobby** begins in the preloader patch callback. It excludes process creation and earlier bootstrap work. It ends when `FejdStartup.Start` returns. Intro playback and menu input can continue afterward.
- **Lobby to World** starts at `TransitionToMainScene`. A direct call to `LoadMainScene` starts a session only if none is running. Compare matching entry points. The total ends at the return of `Game.SpawnPlayer`.
- **Server Startup** ends at `ZNet.OnGenerationFinished`. Dedicated servers have no local player readiness check.
- **Additional measurements** use the same clock. On a client or local host, readiness is the first sample at or after spawn with both a local player and a heightmap at that position. Input, remote synchronization and delayed mod work may still be pending. The profiler samples for 10 seconds after successful spawn or dedicated server startup. It reports the longest gap between consecutive full frame samples, including waits and unrelated work. A stalled frame may end the observation late. Readiness must be observed within the window.

Logout, failure and a new connection can end a session early. Keep these outcomes separate from successful runs. The main report can be written a frame or more after the end timestamp. A reconnect can invalidate its callback breakdown. The detailed summary flags this as `detailsCurrent = false`.

## Overview

The header shows startup and the latest world entry. Each attempt remains in the log, including its role and any failure status. Dedicated servers show server startup only. Reopen the log if your viewer does not refresh the header.

Times use seconds. Stages are consecutive intervals between milestones. The five longest intervals of at least 0.01 seconds appear separately. Other covers the rest. Percentages use the unrounded session total and may not add to 100 after rounding. A positive share that would round to zero appears as <1%.

The mod rankings show up to ten entries per group, each at least 0.01 seconds. Initialization covers construction, Awake and OnEnable. Start measures eligible declared methods. Mod callbacks cover measured synchronous Harmony callbacks on ObjectDB.Awake and ZNetScene.Awake. A missing entry can fall below the cutoff or outside these paths. Removing a mod will not necessarily save the displayed time.

## Update and asset timing

- **Plugin Update** covers synchronous, parameterless `void Update()` methods on registered BepInEx plugins from `ZoneSystem.Start` to the end of world loading. Scene components and later coroutine work are outside this scope.
- **AssetBundle.LoadAsset** times the outermost synchronous `LoadAsset(string, Type)` calls on the main thread during startup and world entry. The string-only and generic overloads use that same method. Counts include calls that throw. Async requests, bundle file reads outside this method and `LoadAllAssets` are outside its scope.
- The owner is the active measured Harmony callback, plugin construction or plugin Update. The owner identifies the calling scope and can include work performed by other code. Calls with no measured owner appear as `(unattributed)`. The profiler does not walk the stack for each request.
- **After ready** rankings cover only the extra server observation. For example, 6 seconds of asset loading inside an 8-second Update explains part of those 8 seconds. The durations overlap.
- **Update and asset hook setup and removal** measures the time spent installing and removing these probes. It excludes per-call overhead. Setup can affect stage times. The temporary hooks are removed on completion or cancellation. A five-minute limit from `ZoneSystem.Start` bounds the probes if world loading never completes. A missing method or hook conflict can leave gaps in the rankings.

## Detailed measurements

Both build configurations on `codex/detailed-profiling` add full tables, selected reference probes and a bounded observation period. They show six decimal places in seconds. Display precision does not guarantee clock accuracy. The same profiling switch controls both builds.

Elapsed time includes waiting, JIT compilation, garbage collection and instrumentation. Do not sum nested rows or subtract setup costs to predict an uninstrumented run.

| Record | Meaning |
| --- | --- |
| `milestone` | Chronological elapsed time and time to the next milestone. When a single measured call fits the interval, execution and remaining time are shown separately. Empty cells mean unavailable. |
| `summary` | Outcome, total time, entry, role, configuration and failure timing. The total includes any measured setup inside its boundaries. |
| `logging` | Start and end log policies when they differ. |
| `pluginVersion` | Plugin GUIDs and versions at startup. |
| `workDropped` | Number of reports omitted after the session reached its group limit. |
| `lifecycle` | Inclusive time from prefix to finalizer, summed across calls. Nested phases overlap. |
| `plugin` | Plugin construction, Awake and OnEnable during Chainloader. The profiler also records eligible declared Start methods. An iterator return measures creation only. |
| `chainloader` | Includes work outside plugin construction, such as loading, dependency checks, setup and config flushes. |
| `deepSetup` | Detailed callback setup duration, new and reused hooks, skips and failures. A second join in the same process can be cheaper. |
| `deepPlugin` | Synchronous callback time inside ObjectDB.Awake and ZNetScene.Awake during a join or dedicated startup. Subtracts other measured child callbacks on the same thread. A framework may still include its subscribers. |
| `work` | Completed operations grouped by reporter, operation, outcome and receipt phase. Includes count, first, maximum and total seconds. Divide total by count for the mean. |
| `observation` | Post-completion coverage, player/terrain readiness if observed, and frame gaps. Missing values mean unavailable. |

The profiler temporarily measures `Harmony.PatchAll(Assembly)` during plugin loading, grouped by Harmony owner ID. This covers calls that reach this overload. Setup and registration are also inside broader timings. It does not enumerate every method in every plugin.

After Chainloader, the profiler attempts to time a small set of named synchronous methods in BossRules, CreatureManager, DataForge, DropNSpawn, HarnessPrefabs, LevelNStat and YouAreNotWorthy. See [ReferenceProbes.cs](ReferenceProbes.cs) for the exact targets. Missing or incompatible targets are skipped. These optional hooks remain installed for the process so reconnects can reuse them. Outside a session they collect no samples. A missing row can mean no call, an earlier call before hook installation, an unsupported build or work outside the observation window.

DropNSpawn's `ShouldSkipAutoUpdate` result measures the reference reuse decision only. A false result can have several causes. Network payload, asset bundle and media caches have independent state. Never infer a cache hit from the presence of YAML, a short duration or a second launch alone.

## Comparing runs

Each process writes one UTF-8 .log file. The reader accepts format 2 and earlier format 1 text reports. It groups records by file and session heading. Observations and work can arrive before or after the main report. Detailed tables are tab-separated. Backslash, tab, carriage return and newline are escaped inside their cells.

Default output includes TotalSeconds and compatible millisecond columns. For an upper bound, TotalBelowSeconds, BelowSeconds or ShareBelowPercent holds the bound and the exact value is empty. Use -Section stages or -Section rankings for the displayed lists. Raw detail sections keep the source units (seconds in format 2, milliseconds in format 1).

Run these examples from the repository root. Review plugin names and paths before sharing exports.

~~~powershell
$logs = 'C:\path\to\LoadTimeProfiler\*.log'
./tools/Read-LoadProfiles.ps1 $logs | Export-Csv runs.csv -NoTypeInformation -Encoding UTF8
./tools/Read-LoadProfiles.ps1 $logs -Section stages | Export-Csv stages.csv -NoTypeInformation -Encoding UTF8
./tools/Read-LoadProfiles.ps1 $logs -Section rankings | Export-Csv mods.csv -NoTypeInformation -Encoding UTF8
~~~

Keep the world, role, entry, mod versions, logging and accelerator settings matched. Record reference regeneration, reuse and invalidation separately. Use private copies of saves and config when testing. Alternate variants, repeat each condition at least three times, and report the median and range. Use the same external clock for runs with timing disabled and runs without the patcher. A profiler's own total cannot measure its full cost.

## Optional work reporting

The optional work reporting API belongs to this branch. Check for it before registering an integration. API durations remain in milliseconds. Other mods can provide their own cache or generation measurements without a required dependency. Look up the already loaded patcher assembly once and cache delegates to the public static members of `LoadTimeProfiler.WorkTiming`. Skip reporting if either signature is unavailable. Do not load another copy of the patcher.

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
