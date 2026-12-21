# Reading a loading profile

Set `ProfilingEnabled = true` (the default) under `[General]` to collect a report. Set it to `false` to disable timing. Logging, translation caching, automatic config writes, timeout protection and optional config reload have independent settings. Restart after changes to General.

If a test build wrote `ProfilingMode`, an explicit valid `ProfilingEnabled` takes precedence. Otherwise `Off` disables timing and either `Basic` or `Detailed` enables profiling. Old `JsonReportEnabled` and `ObservationSeconds` entries are ignored. You can remove those three old keys after setting the switch.

## Boundaries

- **Start to Lobby** begins in the preloader patch callback. It excludes process creation and earlier bootstrap work. It ends when `FejdStartup.Start` returns. Intro playback and menu input can continue afterward.
- **Lobby to World** starts at `TransitionToMainScene`. A direct call to `LoadMainScene` starts a session only if none is running. Compare matching entry points. The total ends at the return of `Game.SpawnPlayer`.
- **Server Startup** ends at `ZNet.OnGenerationFinished`. The dedicated server report waits for three more frames. **After server ready** measures the time from that boundary through three coroutine resumptions and shows the longest interval, including the first wait. Frame pacing, game work and other mods all contribute. This interval is separate from the startup total.

Logout, failure or a new connection can end an attempt early. Compare completed attempts separately. The final breakdown can be deferred by a few frames. If a reconnect replaces the measured callbacks before the report is ready, the log keeps the totals and explains why the breakdown is missing.

## Standard report

The filename records the start date and time. Each finished attempt adds a numbered section with its elapsed time, role and any failure status. The file can be empty until startup finishes. Dedicated servers show server startup only.

Times use seconds. Both builds show two decimals. A positive total below 0.01 seconds appears as <0.01 s. Stages are consecutive intervals between milestones. The five longest intervals of at least 0.01 seconds appear separately. Other covers the rest. Percentages use the unrounded session total and may not add to 100 after rounding. A positive share that would round to zero appears as <1%.

The mod rankings show up to ten entries per group. Each mod must reach 0.10 seconds before rounding, summed within that group. Empty groups are omitted. Initialization covers construction, Awake and OnEnable. The standard patcher skips individual plugin Start methods. Mod callbacks cover measured synchronous Harmony callbacks on ObjectDB.Awake and ZNetScene.Awake. Mod timings can overlap stages, so adding them to stage times would double count work. Removing a mod will not necessarily save the displayed time.

## Update and asset timing

- **Plugin Update** covers synchronous, parameterless `void Update()` methods on registered BepInEx plugins from `ZoneSystem.Start` to the end of world loading. Scene components and later coroutine work are outside this scope.
- **AssetBundle.LoadAsset** times the outermost synchronous `LoadAsset(string, Type)` calls on the main thread during startup and world entry. The string-only and generic overloads use that same method. Counts include calls that throw. Async requests, bundle file reads outside this method and `LoadAllAssets` are outside its scope.
- The owner is the active measured Harmony callback, plugin construction or plugin Update. The owner identifies the calling scope and can include work performed by other code. Calls with no measured owner appear as `(unattributed)`. The profiler does not walk the stack for each request.
- **After ready** rankings cover only the extra server observation. For example, 6 seconds of asset loading inside an 8-second Update explains part of those 8 seconds. The durations overlap.
- **Update and asset hook setup and removal** measures the time spent installing and removing these probes. It excludes per-call overhead. Setup can affect stage times. The temporary hooks are removed on completion or cancellation. A five-minute limit from `ZoneSystem.Start` bounds the probes if world loading never completes. A missing method or hook conflict can leave gaps in the rankings.

## Choosing a build

On `main`, Debug and Release use the same compact instrumentation and report. The separate local `codex/detailed-profiling` branch adds per-operation timing, reference probes and a short observation after loading. Use it for occasional investigations and check its targets against the installed mods. Its optional `WorkTiming` API is available only on that branch. Install one patcher at a time.

## Comparing runs

Each process writes one UTF-8 .log file. The reader recognizes compact reports by their numbered sections and elapsed times. It labels these reports Standard and also reads older formats 1 and 2. It groups records by file and session heading. It also accepts the extra tables in historical Debug logs and logs from the detailed branch.

Default output includes TotalSeconds and compatible millisecond columns. Dedicated server observations add ReadyFrames, AfterReadySeconds and LongestIntervalSeconds. For an upper bound, TotalBelowSeconds, BelowSeconds or ShareBelowPercent holds the bound and the exact value is empty. Use -Section stages or -Section rankings for the displayed lists. Asset rankings include a Calls column. Raw detail sections keep the source units (seconds in format 2, milliseconds in format 1).

Run these examples from the repository root. Review plugin names and paths before sharing exports.

~~~powershell
$logs = 'C:\path\to\LoadTimeProfiler\*.log'
./tools/Read-LoadProfiles.ps1 $logs | Export-Csv runs.csv -NoTypeInformation -Encoding UTF8
./tools/Read-LoadProfiles.ps1 $logs -Section stages | Export-Csv stages.csv -NoTypeInformation -Encoding UTF8
./tools/Read-LoadProfiles.ps1 $logs -Section rankings | Export-Csv mods.csv -NoTypeInformation -Encoding UTF8
~~~

Keep the world, role, entry, mod versions, logging and accelerator settings matched. Record reference regeneration, reuse and invalidation separately. Use private copies of saves and config when testing. Alternate variants, repeat each condition at least three times, and report the median and range. Use the same external clock for runs with timing disabled and runs without the patcher. A profiler's own total cannot measure its full cost.
