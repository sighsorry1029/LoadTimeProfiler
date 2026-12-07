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
    [IO.File]::WriteAllText($old, 'Report format: 99')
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
    $raw = & $reader $debugLog -Section work
    if ($raw.totalSeconds -ne 0.000123 -or $raw.plugin -cne 'A\B') { throw 'Debug detail parsing failed.' }
    # The branch label changed independently of the compiler configuration.
    [IO.File]::WriteAllLines($debugLog, ($detail -replace 'Build: Debug','Build: Detailed' -replace '\|', [char]9))
    $branch = @(& $reader $debugLog)
    if ($branch.Count -ne 1 -or $branch[0].Build -ne 'Detailed' -or $branch[0].TotalSeconds -ne $server.TotalSeconds) {
        throw 'Detailed branch compatibility failed.'
    }
    'Report reader tests passed.'
} finally {
    [Threading.Thread]::CurrentThread.CurrentCulture = $original
    foreach ($file in $first,$second,$old,$csv,$standard,$debugLog) { [IO.File]::Delete($file) }
    [IO.Directory]::Delete($root)
}
