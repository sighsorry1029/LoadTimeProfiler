# No game, build or installed modules required.
$ErrorActionPreference = 'Stop'
$reader = Join-Path $PSScriptRoot '../tools/Read-LoadProfiles.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ('LoadTimeProfiler-reader-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $root
$first = Join-Path $root 'first.log'
$second = Join-Path $root 'second.log'
$old = Join-Path $root 'old.log'
$standard = Join-Path $root 'standard.log'
$debugLog = Join-Path $root 'debug.log'
$csv = Join-Path $root 'work.csv'
$original = [Threading.Thread]::CurrentThread.CurrentCulture
try {
    [Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::GetCultureInfo('de-DE')
    $fixture = @(
        'LoadTimeProfiler','Report format: 1','',
        '[Startup #1]','[summary]','profile|Start To Lobby','totalMs|90.012','detailsCurrent|true','configChanged|false','',
        '[pluginVersion]','guid|version','fixture|1.0.3','',
        '[chainloader]','pluginStartSetupMs|0.000','',
        '[Connection #1]','[observation]','status|completed','readyMs|42.125','maxFrameMs|','',
        '[work]','plugin|operation|count|totalMs|outcome','fixture|A\\nB\tC\nD\rE|2|20.325|returned',
        'fixture|small|1|3.200|','broken|row','',
        '[future]','ignored|data','',
        '[Connection #2]','[summary]','profile|Lobby To World','totalMs|51.020','',
        '[Connection #1]','[summary]','profile|Lobby To World','totalMs|40.900','',
        '[deepSetup]','installed|4','elapsedMs|0.625','',
        '[Connection #3]','[work]','plugin|operation|count|totalMs|outcome','fixture|orphan|1|1.001|returned'
    )
    [IO.File]::WriteAllLines($first, ($fixture -replace '\|', [char]9))
    [IO.File]::WriteAllLines($second, @('Report format: 1','[Connection #1]','[summary]',('totalMs' + [char]9 + '111.100')))
    [IO.File]::WriteAllLines($old, @('Report format: 99','[Startup #1]','Start to Lobby    10.00 s    client'))
    $runs = @(& $reader (Join-Path $root '*.log') -WarningAction SilentlyContinue -WarningVariable warnings)
    if ($runs.Count -ne 4 -or $warnings.Count -ne 2) { throw 'Missing-session or unsupported-file handling failed.' }
    $start = $runs | Where-Object Session -eq 'Startup/1'
    if (!$start.DetailsCurrent -or $start.ConfigChanged -isnot [bool] -or $start.ConfigChanged -or
        $null -eq $start.PluginStartSetupMs -or $start.PluginStartSetupMs -ne 0) { throw 'Boolean or zero conversion failed.' }
    $join = $runs | Where-Object { $_.File -eq $first -and $_.Session -eq 'Connection/1' }
    if ($join.ReadyMs -ne 42.125 -or $join.TotalMs -ne 40.9 -or $join.DeepSetupMs -ne 0.625 -or
        $join.NewHooks -ne 4 -or $null -ne $join.MaxFrameMs) { throw 'Out-of-order session join failed.' }
    $others = $runs | Where-Object { $_ -ne $join -and $null -ne $_.ReadyMs }
    if ($others) { throw 'Values leaked across sessions or files.' }
    $versions = @(& $reader $first -Section pluginVersion)
    if ($versions.Count -ne 1 -or $versions[0].version -ne '1.0.3') { throw 'Plugin version table failed.' }
    $summary = @(& $reader @($first,$second) -Section summary)
    if ($summary.Count -ne 4 -or $summary[0].profile -ne 'Start To Lobby') { throw 'Raw summary selection failed.' }
    $work = @(& $reader $first -Section work -WarningAction SilentlyContinue -WarningVariable warnings | Sort-Object totalMs -Descending)
    $decoded = 'A\nB' + [char]9 + 'C' + [char]10 + 'D' + [char]13 + 'E'
    if ($warnings.Count -ne 1 -or $work.Count -ne 3 -or $work[0].operation -cne $decoded -or
        $work[0].count -ne 2 -or $work[0].totalMs -isnot [double] -or $work[2].Session -ne 'Connection/3') {
        throw 'Table recovery, escaping, numeric sorting or partial report handling failed.'
    }
    $work | Export-Csv -LiteralPath $csv -NoTypeInformation -Encoding UTF8
    $roundtrip = @(Import-Csv -LiteralPath $csv)
    if ($roundtrip.Count -ne 3 -or $roundtrip[0].operation -cne $decoded) { throw 'CSV round trip failed.' }
    $compact = @(
        'Report format: 2','Build: Standard','Start to Lobby    39.66 s','Lobby to World    24.56 s','',
        '[Startup #1]','Start to Lobby    39.66 s    client','',
        '[Stages]','  30.82 s   78%   Plugin loading','  0.12 s   <1%   Other','',
        '[Plugin initialization]','    7.76 s    Example Mod','    1.55 s    A\tB','',
        '[Plugin Start]','    0.11 s    Another Mod','',
        '[Connection #1]','Lobby to World    24.56 s    host','',
        '[Mod callbacks]','    0.58 s    Example Mod','',
        '[Connection #2]','Lobby to World    <0.01 s    remote    failed','',
        '[Stages]','   <0.01 s  100%   Other','',
        '[Connection #3]','Lobby to World    0.00 s    client    cancelled'
    )
    [IO.File]::WriteAllLines($standard, $compact)
    $detail = @(
        'Report format: 2','Build: Debug',
        '[Startup #1]','[observation]','status|completed','maxFrameSeconds|0.024005','',
        '[Startup #1]','Server Startup    39.659916 s    dedicated','',
        '[Stages]','  30.822045 s  78%  Plugin loading','',
        '[summary]','totalSeconds|39.659916','game|1.0.32','',
        '[chainloader]','pluginStartSetupSeconds|0.027943','',
        '[harmony]','count|10','rebuilds|7','rebuildSeconds|0.143','queued|5','flushed|2','failed|0','',
        '[harmonyBuild]','rebuildSeconds|elapsedSeconds|count|target','0.125|0.188|6|Hud.Void Update()','',
        '[lifecycle]','inclusiveSeconds|count|name','1.123456|320|ObjectDB.UpdateRegisters','',
        '[work]','totalSeconds|count|plugin','0.000123|2|A\\B'
    )
    [IO.File]::WriteAllLines($debugLog, ($detail -replace '\|', [char]9))
    $mixed = @(& $reader @($second,$standard,$debugLog))
    if ($mixed.Count -ne 6) { throw 'Wrong number of mixed-format sessions.' }
    $compactRuns = @($mixed | Where-Object Build -eq 'Standard')
    if ($compactRuns.Count -ne 4 -or $compactRuns[0].TotalSeconds -ne 39.66 -or
        $compactRuns[1].TotalMs -ne 24560 -or $compactRuns[1].Role -ne 'host' -or
        $compactRuns[1].Result -ne 'completed' -or $compactRuns[2].Result -ne 'failed' -or
        $compactRuns[2].TotalBelowSeconds -ne 0.01 -or $null -ne $compactRuns[2].TotalMs -or
        $null -ne $compactRuns[2].TotalSeconds -or $compactRuns[3].Result -ne 'cancelled' -or
        $null -eq $compactRuns[3].TotalMs -or $compactRuns[3].TotalMs -ne 0) { throw 'Compact totals or bounds failed.' }
    $server = $mixed | Where-Object Build -eq 'Debug'
    if ($server.TotalSeconds -ne 39.659916 -or $server.TotalMs -ne 39659.916 -or
        $server.PluginStartSetupMs -ne 27.943 -or $server.MaxFrameMs -ne 24.005 -or
        $server.Game -ne '1.0.32' -or $server.Role -ne 'dedicated') { throw 'Debug summary or unit conversion failed.' }
    $stages = @(& $reader @($standard,$debugLog) -Section stages)
    if ($stages.Count -ne 4 -or $stages[1].ShareBelowPercent -ne 1 -or $null -ne $stages[1].SharePercent -or
        $stages[2].BelowSeconds -ne 0.01 -or $null -ne $stages[2].Seconds -or
        $stages[3].Seconds -ne 30.822045 -or $stages[3].Name -ne 'Plugin loading') { throw 'Stage parsing failed.' }
    $ranks = @(& $reader $standard -Section rankings)
    if ($ranks.Count -ne 4 -or $ranks[1].Name -cne 'A\tB' -or $ranks[2].Group -ne 'Plugin Start' -or
        $ranks[3].Session -ne 'Connection/1' -or $ranks[3].Seconds -ne 0.58) { throw 'Ranking parsing failed.' }
    $summary = & $reader $debugLog -Section harmony
    $build = & $reader $debugLog -Section harmonyBuild
    $registers = & $reader $debugLog -Section lifecycle
    if ($summary.queued -isnot [long] -or $summary.queued -ne 5 -or $summary.rebuilds -ne 7 -or
        $summary.rebuildSeconds -ne 0.143 -or $summary.flushed -ne 2 -or $summary.failed -ne 0 -or
        $build.target -ne 'Hud.Void Update()' -or $build.rebuildSeconds -ne 0.125 -or
        $registers.name -ne 'ObjectDB.UpdateRegisters' -or $registers.count -ne 320 -or
        $registers.inclusiveSeconds -ne 1.123456) { throw 'Build timing or register counts changed.' }
    $raw = & $reader $debugLog -Section work
    if ($raw.totalSeconds -ne 0.000123 -or $raw.plugin -cne 'A\B') { throw 'Debug detail parsing failed.' }
    # The branch label changed independently of the compiler configuration.
    [IO.File]::WriteAllLines($debugLog, ($detail -replace 'Build: Debug','Build: Detailed' -replace '\|', [char]9))
    $branch = @(& $reader $debugLog)
    if ($branch.Count -ne 1 -or $branch[0].Build -ne 'Detailed' -or $branch[0].TotalSeconds -ne $server.TotalSeconds) {
        throw 'Detailed branch compatibility failed.'
    }
    # No metadata or startup section is required. A truncated final attempt must not borrow the last total.
    [IO.File]::WriteAllLines($standard, @(
        'Instrumentation warning: fixture',
        '[Connection #1]','Lobby to World    <0.01 s    remote    failed','Reason: disconnected','',
        '[Connection #2]','Lobby to World    25.85 s    host','',
        '[Stages]','   9.22 s   36%   Waiting for player spawn','',
        '[Mod callbacks]','   0.10 s   Example Mod','',
        '[Connection #3]'
    ))
    $runs = @(& $reader $standard -WarningAction SilentlyContinue -WarningVariable warnings)
    if ($warnings.Count -ne 1 -or $runs.Count -ne 2 -or $runs[0].Build -ne 'Standard' -or
        $runs[0].Result -ne 'failed' -or $runs[0].TotalBelowSeconds -ne 0.01 -or
        $runs[1].Session -ne 'Connection/2' -or $runs[1].Result -ne 'completed' -or
        $runs[1].TotalMs -ne 25850) { throw 'Headerless reconnect handling failed.' }
    $stage = & $reader $standard -Section stages
    $rank = & $reader $standard -Section rankings
    if ($stage.SharePercent -ne 36 -or $rank.Seconds -ne 0.1 -or $rank.Session -ne 'Connection/2') {
        throw 'Headerless stage or ranking parsing failed.'
    }
    [IO.File]::WriteAllLines($standard, @(
        '[Startup #1]','Server Startup    15.33 s    dedicated',
        'Update and asset hook setup and removal: <0.01 s',
        'After server ready (3 frames): 6.92 s    longest interval 6.84 s',
        '[Plugin Update]','  0.12 s   Example Mod',
        '[AssetBundle.LoadAsset]','  0.11 s   Example Mod (2 calls)',
        '[After ready Plugin Update]','  6.80 s   Example Mod',
        '[After ready AssetBundle.LoadAsset]','  6.57 s   Example Mod (133 calls)'
    ))
    $timings = @(& $reader $standard -Section rankings)
    if ($timings.Count -ne 4 -or $timings[3].Group -ne 'After ready AssetBundle.LoadAsset' -or
        $timings[3].Seconds -ne 6.57 -or $timings[3].Calls -ne 133 -or $timings[3].Name -ne 'Example Mod' -or
        $null -ne $timings[2].Calls) { throw 'Update and synchronous asset rankings failed.' }
    $runs = @(& $reader @($standard,$debugLog,$second))
    if ($null -ne $runs[0].HookSetupSeconds -or $runs[0].HookSetupBelowSeconds -ne 0.01 -or
        $runs[0].ReadyFrames -ne 3 -or $runs[0].AfterReadySeconds -ne 6.92 -or
        $runs[0].LongestIntervalSeconds -ne 6.84 -or $null -ne $runs[1].ReadyFrames) {
        throw 'Post-ready observation did not stay separate from startup and other sessions.'
    }
    if ($runs.Count -ne 3 -or $runs[0].Role -ne 'dedicated' -or $runs[0].TotalSeconds -ne 15.33 -or
        $runs[1].Build -ne 'Detailed' -or $runs[2].TotalMs -ne 111.1) { throw 'Mixed headerless and old logs failed.' }
    [IO.File]::WriteAllLines($debugLog, (@(
        'Report format: 2','Build: Detailed','[Connection #4]','Lobby to World    40.100000 s    remote',
        'Update, asset and sync hook setup and removal: 0.024000 s',
        '[ServerSync receive]','  1.333333 s   fixture',
        '[World initialization]','  0.120000 s   Minimap.GenerateWorldMap',
        '[connection]','beforeOtherSeconds|12.003000','saveHook|false','packets|5','',
        '[configSync]','name|bytes|packets|receiveSeconds|saves|saveSeconds','fixture|3151265729|5|1.333333||'
    ) -replace '\|', [char]9))
    $join = & $reader $debugLog -Section connection
    $sync = & $reader $debugLog -Section configSync
    $ranking = @(& $reader $debugLog -Section rankings)
    if ($join.Session -ne 'Connection/4' -or $join.saveHook -isnot [bool] -or $join.saveHook -or
        $join.beforeOtherSeconds -ne 12.003 -or $sync.bytes -isnot [long] -or $sync.packets -ne 5 -or
        $sync.receiveSeconds -ne 1.333333 -or $null -ne $sync.saves -or $ranking.Count -ne 2 -or
        (& $reader $debugLog).HookSetupSeconds -ne 0.024) { throw 'Connection profile parsing failed.' }
    'Report reader tests passed.'
} finally {
    [Threading.Thread]::CurrentThread.CurrentCulture = $original
    foreach ($file in $first,$second,$old,$csv,$standard,$debugLog) { [IO.File]::Delete($file) }
    [IO.Directory]::Delete($root)
}
