<#
.SYNOPSIS
Read compact LoadTimeProfiler text reports and older formats 1 and 2. By default, join timing and readiness
by file and session. TotalSeconds and the existing millisecond columns hold numeric
durations. For a displayed upper bound such as <0.01 s, use TotalBelowSeconds instead.
.PARAMETER Section
Read stages or rankings from the compact report, or request a named detail section.
Detail columns retain the original units (milliseconds in format 1, seconds in format 2).
.EXAMPLE
./tools/Read-LoadProfiles.ps1 '.\*.log' | Export-Csv runs.csv -NoTypeInformation -Encoding UTF8
.EXAMPLE
./tools/Read-LoadProfiles.ps1 '.\*.log' -Section rankings | Sort-Object Seconds -Descending
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position=0)][string[]]$Path,
    [ValidateSet('stages','rankings','summary','observation','chainloader','deepSetup','work','pluginVersion',
                 'deepPlugin','plugin','lifecycle','milestone','workDropped','logging','connection','configSync','harmony','harmonyBuild')]
    [string]$Section
)

$vertical = 'summary','observation','chainloader','deepSetup','connection','harmony'
$escapes = @{ '\' = '\'; t = [char]9; r = [char]13; n = [char]10 }
function Read-Field([string]$name, [string]$value) {
    if ($value.Length -eq 0) { return $null }
    if ($name -match '(Ms|Seconds)$') {
        $number = 0.0
        if ([double]::TryParse($value, [Globalization.NumberStyles]::Float,
                [Globalization.CultureInfo]::InvariantCulture, [ref]$number)) { return $number }
    } elseif ($name -in 'count','frames','installed','existing','skipped','failed','revision','revisionEnd','queued','flushed','rebuilds',
            'hookErrors','receiveHooks','parseHooks','packets','bytes','parses','saves','exceptions') {
        $count = 0L
        if ([long]::TryParse($value, [ref]$count)) { return $count }
    } elseif ($name -in 'detailsCurrent','configChanged','localizationConfigured','coalescingConfigured','saveHook') {
        $flag = $false
        if ([bool]::TryParse($value, [ref]$flag)) { return $flag }
    } else {
        # Decode in one pass so an escaped literal backslash followed by n stays literal.
        return [regex]::Replace($value, '\\([\\trn])', { param($m) $escapes[$m.Groups[1].Value] })
    }
    Write-Warning "Invalid $name at line $line in $($file.Name)"
    return $null
}

function Get-Milliseconds($fields, [string]$name) {
    if ($format -eq 1) { return $fields[$name + 'Ms'] }
    $value = $fields[$name + 'Seconds']
    if ($null -ne $value) { return [math]::Round($value * 1000, 3) }
}

$rankings = 'Plugin initialization','Plugin Start','Mod callbacks','Plugin Update','AssetBundle.LoadAsset',
    'After ready Plugin Update','After ready AssetBundle.LoadAsset','World initialization','ServerSync receive'
$duration = '(?<below><)?(?<time>[0-9]+(?:\.[0-9]+)?)\s+s'
$title = "^\s*(?<profile>Start to Lobby|Lobby to World|Server Startup)\s+$duration\s+(?<role>\S+)(?:\s+(?<status>\S+))?\s*$"
foreach ($file in Get-ChildItem -Path $Path -File) {
    $sessions = [ordered]@{}
    $format = 0
    $build = $null
    $key = $kind = $null
    $line = 0
    foreach ($text in (Get-Content -LiteralPath $file.FullName -Encoding UTF8)) {
        $line++
        if (!$key -and $text -match '^Build: (Debug|Standard|Detailed)\s*$') { $build = $Matches[1]; continue }
        if (!$key -and $text -match '^Report format:') {
            if ($text -notmatch '^Report format: ([12])\s*$') { $format = 0; break }
            $format = [int]$Matches[1]
            continue
        }
        if ($text -match '^\[(Startup|Connection) #([0-9]+)\]$') {
            $key = "$($Matches[1])/$($Matches[2])"
            if (!$sessions.Contains($key)) { $sessions[$key] = @{} }
            $kind = $null
            continue
        }
        if (!$key) { continue }
        if ($format -ne 1 -and !$kind -and $text -match $title) {
            # Headerless standard reports use the same seconds rows as format 2.
            if (!$format) { $format = 2; $build = 'Standard' }
            $m = $Matches
            $seconds = [double]::Parse($m.time, [Globalization.CultureInfo]::InvariantCulture)
            $sessions[$key]['summary'] = [ordered]@{
                File = $file.FullName; Session = $key; profile = $m.profile; role = $m.role
                result = if ($m['status']) { $m.status } else { 'completed' }
                totalSeconds = if (!$m['below']) { $seconds } else { $null }
                totalBelowSeconds = if ($m['below']) { $seconds } else { $null }
            }
            continue
        }
        if (!$format) { continue }
        if ($text -match "^Update(?: and asset|, asset and sync) hook setup and removal: $duration$" -and $sessions[$key]['summary']) {
            $field = if ($Matches['below']) { 'HookSetupBelowSeconds' } else { 'HookSetupSeconds' }
            $sessions[$key]['summary'][$field] = [double]$Matches.time
            continue
        }
        if ($text -match '^After server ready \((\d+) frames\): (<)?(\d+\.\d+) s\s+longest interval (<)?(\d+\.\d+) s$' -and $sessions[$key]['summary']) {
            $summary = $sessions[$key]['summary']
            $summary['ReadyFrames'] = [int]$Matches[1]
            $field = if ($Matches[2]) { 'AfterReadyBelowSeconds' } else { 'AfterReadySeconds' }
            $summary[$field] = [double]$Matches[3]
            $field = if ($Matches[4]) { 'LongestIntervalBelowSeconds' } else { 'LongestIntervalSeconds' }
            $summary[$field] = [double]$Matches[5]
            continue
        }
        if ($text -match '^\[([^\]]+)\]$') {
            $kind = $Matches[1]
            $columns = $null
            continue
        }
        if ($text.Length -eq 0) { $kind = $null; continue }
        if ($format -eq 2 -and ($kind -eq 'Stages' -or $kind -in $rankings)) {
            if (!(($Section -eq 'stages' -and $kind -eq 'Stages') -or
                  ($Section -eq 'rankings' -and $kind -in $rankings))) { continue }
            $share = if ($kind -eq 'Stages') { '(?<shareBelow><)?(?<share>[0-9]+)%\s+' } else { '' }
            if ($text -match "^\s*$duration\s+$share(?<name>.+?)\s*$") {
                $seconds = [double]::Parse($Matches.time, [Globalization.CultureInfo]::InvariantCulture)
                $fields = $Matches
                $name = $fields.name
                $calls = $null
                if ($kind -like '*AssetBundle.LoadAsset' -and $name -match '^(.+) \((\d+) calls?\)$') {
                    $name = $Matches[1]
                    $calls = [long]$Matches[2]
                }
                [pscustomobject][ordered]@{
                    File = $file.FullName
                    Session = $key
                    Group = $kind
                    Seconds = if (!$fields['below']) { $seconds } else { $null }
                    BelowSeconds = if ($fields['below']) { $seconds } else { $null }
                    SharePercent = if ($fields.ContainsKey('share') -and !$fields['shareBelow']) { [int]$fields.share } else { $null }
                    ShareBelowPercent = if ($fields['shareBelow']) { [int]$fields.share } else { $null }
                    Name = $name
                    Calls = $calls
                }
            }
            continue
        }
        if (!$kind -or ($Section -and $kind -ne $Section)) { continue }

        if ($kind -in $vertical) {
            $cells = $text.Split([char]9)
            if ($cells.Length -ne 2 -or !$cells[0] -or $cells[0] -in 'File','Session') {
                Write-Warning "Skipping malformed $kind field at line $line in $($file.Name)"
                continue
            }
            if (!$sessions[$key][$kind]) {
                $sessions[$key][$kind] = [ordered]@{ File = $file.FullName; Session = $key }
            }
            $sessions[$key][$kind][$cells[0]] = Read-Field $cells[0] $cells[1]
        } elseif ($Section) {
            $cells = $text.Split([char]9)
            if (!$columns) {
                $columns = $cells
                if (($columns -contains '') -or ($columns -contains 'File') -or ($columns -contains 'Session') -or
                    @($columns | Select-Object -Unique).Count -ne $columns.Length) {
                    Write-Warning "Skipping malformed $kind table at line $line in $($file.Name)"
                    $kind = $null
                }
                continue
            }
            if ($columns.Length -ne $cells.Length) {
                Write-Warning "Skipping incomplete $kind row at line $line in $($file.Name)"
                continue
            }
            $row = [ordered]@{ File = $file.FullName; Session = $key }
            for ($i = 0; $i -lt $columns.Length; $i++) {
                $row[$columns[$i]] = Read-Field $columns[$i] $cells[$i]
            }
            [pscustomobject]$row
        }
    }

    if (!$format) { Write-Warning "Skipping unsupported report $($file.FullName)"; continue }
    foreach ($key in $sessions.Keys) {
        $data = $sessions[$key]
        if ($Section) {
            if ($data[$Section]) { [pscustomobject]$data[$Section] }
            continue
        }
        $s = $data['summary']
        foreach ($optional in 'observation','chainloader','deepSetup') {
            if (!$data.ContainsKey($optional)) { $data[$optional] = @{} }
        }
        if (!$s) { Write-Warning "Missing summary for $key in $($file.Name)"; continue }
        $total = Get-Milliseconds $s 'total'
        if ($null -eq $total -and $null -eq $s['totalBelowSeconds']) {
            Write-Warning "Missing duration for $key in $($file.Name)"
            continue
        }
        [pscustomobject][ordered]@{
            File = $file.FullName
            Session = $key
            Build = $build
            Profile = $s['profile']
            Game = $s['game']
            Mode = $s['mode']
            Role = $s['role']
            Entry = $s['entry']
            Result = $s['result']
            TotalSeconds = if ($format -eq 2) { $s['totalSeconds'] } else { $total / 1000 }
            TotalBelowSeconds = $s['totalBelowSeconds']
            TotalMs = $total
            HookSetupSeconds = $s['HookSetupSeconds']
            HookSetupBelowSeconds = $s['HookSetupBelowSeconds']
            ReadyFrames = $s['ReadyFrames']
            AfterReadySeconds = $s['AfterReadySeconds']
            AfterReadyBelowSeconds = $s['AfterReadyBelowSeconds']
            LongestIntervalSeconds = $s['LongestIntervalSeconds']
            LongestIntervalBelowSeconds = $s['LongestIntervalBelowSeconds']
            ReadyMs = Get-Milliseconds $data['observation'] 'ready'
            Observation = $data['observation']['status']
            MaxFrameMs = Get-Milliseconds $data['observation'] 'maxFrame'
            PluginStartSetupMs = Get-Milliseconds $data['chainloader'] 'pluginStartSetup'
            DeepSetupMs = Get-Milliseconds $data['deepSetup'] 'elapsed'
            NewHooks = $data['deepSetup']['installed']
            ReusedHooks = $data['deepSetup']['existing']
            Localization = $s['localizationConfigured']
            Coalescing = $s['coalescingConfigured']
            ConfigChanged = $s['configChanged']
            DetailsCurrent = $s['detailsCurrent']
        }
    }
}
