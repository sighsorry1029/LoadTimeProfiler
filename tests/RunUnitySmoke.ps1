<#
Run a native headless Valheim client or guarded dedicated-runtime smoke test.
ConfigManager is included only when its DLL is explicitly provided.
GameTest reserves the selected role, substitutes a private preloader and keeps
logs in a separate run directory. The driver and selected fixtures run with
the VTM offline adapter. The original loader is restored after the process exits.

Examples:
  ./tests/RunUnitySmoke.ps1 -PrepareOnly
  ./tests/RunUnitySmoke.ps1 -AssemblyPath C:/path/to/LoadTimeProfiler.dll
  ./tests/RunUnitySmoke.ps1 -BasicProfiling
  ./tests/RunUnitySmoke.ps1 -DetailedProfiling
  ./tests/RunUnitySmoke.ps1 -DisableProfiling
  ./tests/RunUnitySmoke.ps1 -DisableStartupFeatures
  ./tests/RunUnitySmoke.ps1 -DisableLogFiltering -ConfigManagerAssemblyPath C:/path/to/ConfigManager.dll
  ./tests/RunUnitySmoke.ps1 -ConfigManagerAssemblyPath C:/path/to/ConfigManager.dll
  ./tests/RunUnitySmoke.ps1 -ConfigManagerAssemblyPath C:/path/to/ConfigManager.dll -ShutUpConflictFixture
  ./tests/RunUnitySmoke.ps1 -EnableConfigAutoReload -DisableStartupFeatures
  ./tests/RunUnitySmoke.ps1 -DedicatedRuntime -GameExecutable D:/path/to/valheim_server.exe -LoaderDirectory C:/path/to/Valheim -EnableConfigAutoReload

Uses the existing Debug DLL by default and only compiles the probe. The
default run checks Standard reports, all four experimental defaults and timeout protection.
BasicProfiling omits mod callback attribution. DetailedProfiling requests
extra timings. DisableProfiling leaves experiments and timeout protection on.
DisableStartupFeatures sets experiments explicitly to None and disables profiling and timeout protection.
Automatic caches and log policies remain independent in all four modes.
All modes start with a partial cfg containing a custom label, an unlabeled
row and two same-name plugin fixtures with different GUIDs. Initial
fixture A groups are Errors, Warnings and fixture B has all four groups.
Unconfigured plugin GUIDs default to Errors, Warnings. Unowned loggers and
Unity output always pass. Enabled filtering exercises all 16 group combinations with the reload timer.
DisableLogFiltering tests pass-through, no owner patches, and General-only UI.
The optional Manager checks exercise real collected settings and callbacks;
headless execution does not validate the visible OnGUI rendering or controls.
They also edit isolated cfg documents containing unrelated unknown sections,
invalid sibling values and old-shaped sections without migrating those names.
ShutUpConflictFixture loads a no-op test assembly named ShutUp to exercise the
production conflict detector and read-only Manager rows. It does not execute
the original ShutUp mod or validate that mod's filtering behavior.
DedicatedRuntime requires the actual server executable and uses probe-only
Harmony guards to stop FejdStartup/ZNet Awake before platform login or world
startup. It validates server Mono/Unity/BepInEx execution, not a listening
server, multiplayer synchronization or world gameplay. It disables timing and
timeouts, but checks the default optimization flags unless DisableStartupFeatures is set.
#>
param(
    [string]$AssemblyPath,
    [string]$ConfigManagerAssemblyPath,
    [string]$GameExecutable = 'C:/Program Files (x86)/Steam/steamapps/common/Valheim/valheim.exe',
    [string]$LoaderDirectory,
    [string]$BepInExCorePath = 'C:/Program Files (x86)/Steam/steamapps/common/Valheim/BepInEx/core',
    [ValidateRange(10, 180)]
    [int]$TimeoutSeconds = 120,
    [switch]$PrepareOnly,
    [switch]$BasicProfiling,
    [switch]$DetailedProfiling,
    [switch]$DisableProfiling,
    [switch]$DisableStartupFeatures,
    [switch]$EnableConfigAutoReload,
    [switch]$DedicatedRuntime,
    [switch]$DisableLogFiltering,
    [switch]$DisableLogOutputBackup,
    [switch]$ShutUpConflictFixture
)

$ErrorActionPreference = 'Stop'
if ($BasicProfiling -and $DetailedProfiling) { throw 'Choose one profiling mode.' }
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'The native smoke runner requires Windows.'
}
if ($DedicatedRuntime -and !$PSBoundParameters.ContainsKey('GameExecutable')) { $GameExecutable='D:\SteamLibrary\steamapps\common\Valheim dedicated server\valheim_server.exe' }
$GameExecutable = (Resolve-Path -LiteralPath $GameExecutable).Path
$BepInExCorePath = (Resolve-Path -LiteralPath $BepInExCorePath).Path
if (-not $AssemblyPath) { $AssemblyPath = Join-Path $PSScriptRoot '../bin/Debug/LoadTimeProfiler.dll' }
$AssemblyPath = (Resolve-Path -LiteralPath $AssemblyPath).Path
if ($ConfigManagerAssemblyPath) {
    $ConfigManagerAssemblyPath = (Resolve-Path -LiteralPath $ConfigManagerAssemblyPath).Path
}
$gameSource = Split-Path $GameExecutable
$gameName = [IO.Path]::GetFileNameWithoutExtension($GameExecutable)
if ($DedicatedRuntime) {
    if ($gameName -ne 'valheim_server') { throw 'DedicatedRuntime requires valheim_server.exe.' }
    if ($ConfigManagerAssemblyPath) { throw 'DedicatedRuntime intentionally excludes the client ConfigManager UI.' }
    $DisableProfiling = $true
} elseif ($gameName -eq 'valheim_server') {
    throw 'Use -DedicatedRuntime for the server executable so isolation guards are installed.'
}
if (!$LoaderDirectory) { $LoaderDirectory = if($DedicatedRuntime){Split-Path -Parent (Split-Path -Parent $BepInExCorePath)}else{$gameSource} }
$LoaderDirectory = (Resolve-Path -LiteralPath $LoaderDirectory).Path
$doorstopVersion = [IO.File]::ReadAllText((Join-Path $LoaderDirectory '.doorstop_version')).Trim()
if ($doorstopVersion -ne '4.4.0') { throw "Doorstop $doorstopVersion has not been validated by this runner." }

$gt=[IO.Path]::GetFullPath("$PSScriptRoot/../GameTest")
. "$gt/tools/Scenario.ps1"
$mode=if($DedicatedRuntime){'Server'}else{'Client'}
$source=@{}
$source[$mode+'Source']=$gameSource
$session=Enter-ValheimScenario -GameTest $gt -Name UnitySmoke -Mode $mode -Native -Loader $LoaderDirectory -CorePath $BepInExCorePath @source
try {
    $scratch=Join-Path $session.LogRoot $mode
    $saves=Join-Path $session.SaveRoot $mode
    $game=$session.$mode
    $bepRoot=Join-Path $game 'BepInEx'
    $core=Join-Path $bepRoot 'core'
    $config=Join-Path $bepRoot 'config'
    $plugins=Join-Path $bepRoot 'plugins'
    $initial = @(Get-ChildItem -LiteralPath $plugins -Force)
    if ($initial.Count -ne 1 -or $initial[0].PSIsContainer -or $initial[0].Name -ne 'ValheimTestManager.Offline.dll') {
        throw 'Expected only the VTM offline adapter before staging Unity smoke fixtures.'
    }
    $patchers=Join-Path $bepRoot 'patchers'
    Write-Host "Native smoke logs $scratch"
$temporaryExecutable = Join-Path $game ([IO.Path]::GetFileName($GameExecutable))
$preloaderPath = Join-Path $core 'BepInEx.Preloader.dll'

# Metadata only: do not execute or initialize the preloader while auditing paths.
# Load from bytes so this PowerShell process releases the per-run file before restore.
[void][Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Join-Path $core 'Mono.Cecil.dll')))
$preloader = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($preloaderPath)
$bepAssembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly((Join-Path $core 'BepInEx.dll'))
try {
    $runnerType = $preloader.MainModule.Types | Where-Object FullName -eq 'BepInEx.Preloader.PreloaderRunner'
    $runner = $runnerType.Methods | Where-Object Name -eq 'PreloaderPreMain'
    $envType = $preloader.MainModule.Types | Where-Object FullName -eq 'BepInEx.Preloader.EnvVars'
    $envMethod = $envType.Methods | Where-Object Name -eq 'LoadVars'
    $entryType = $preloader.MainModule.Types | Where-Object FullName -eq 'Doorstop.Entrypoint'
    $entryMethod = $entryType.Methods | Where-Object Name -eq 'Start'
    $pathsType = $bepAssembly.MainModule.Types | Where-Object FullName -eq 'BepInEx.Paths'
    $pathsMethod = $pathsType.Methods | Where-Object Name -eq 'SetExecutablePath'
    if (!$runner -or !$envMethod -or !$entryMethod -or !$pathsMethod) { throw 'Required preloader path methods are absent.' }
    $runnerIl = @($runner.Body.Instructions | ForEach-Object ToString)
    $envIl = @($envMethod.Body.Instructions | ForEach-Object ToString)
    $pathsIl = @($pathsMethod.Body.Instructions | ForEach-Object ToString)
    $entryIl = @($entryMethod.Body.Instructions | ForEach-Object ToString)
    $runnerText = $runnerIl -join "`n"
    $envText = $envIl -join "`n"
    $pathsText = $pathsIl -join "`n"
    if ($runnerText -notmatch '(?s)get_DOORSTOP_INVOKE_DLL_PATH\(\).*GetFullPath\(System.String\).*ldc.i4.2.*ParentDirectory\(System.String,System.Int32\).*SetExecutablePath\(System.String,System.String,System.String,System.String\[\]\)' -or
        $envText -notmatch '(?s)ldstr "DOORSTOP_INVOKE_DLL_PATH".*GetEnvironmentVariable\(System.String\).*set_DOORSTOP_INVOKE_DLL_PATH' -or
        $pathsText -notmatch '(?s)ldarg.1.*brtrue.*set_BepInExRootPath\(System.String\).*set_ConfigPath\(System.String\).*set_PluginPath\(System.String\).*set_PatcherPluginPath\(System.String\)') {
        throw 'Preloader target-to-root isolation could not be verified. No native process was launched.'
    }
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetDirectoryName($preloaderPath)) -ne $bepRoot) {
        throw 'Target preloader does not resolve to the temporary BepInEx root.'
    }
    $audit = @("BepInEx: $($bepAssembly.Name.FullName)", "Doorstop: $doorstopVersion", "Executable: $temporaryExecutable", "Target: $preloaderPath", "Expected BepInEx root: $bepRoot", '', 'PreloaderRunner:') + $runnerIl + @('', 'EnvVars:') + $envIl + @('', 'Paths:') + $pathsIl + @('', 'Emergency log path (temporary executable directory):') + $entryIl
    [IO.File]::WriteAllLines((Join-Path $scratch 'isolation-audit.txt'), [string[]]$audit)
}
finally {
    $preloader.Dispose()
    $bepAssembly.Dispose()
}

$projectPath = Join-Path $PSScriptRoot '../LoadTimeProfiler.csproj'
$propertyJson = & dotnet msbuild $projectPath -nologo '-getProperty:MSBuildToolsPath,TargetFrameworkVersion'
if ($LASTEXITCODE -ne 0) { throw 'Could not evaluate compiler paths.' }
$properties = ($propertyJson -join [Environment]::NewLine | ConvertFrom-Json).Properties
# Product references and runtime assets use the original game assemblies.
# The role runtime uses the versioned read-only StreamingAssets cache.
# Never run the main project's deployment/package targets from this runner.
[IO.File]::Copy($AssemblyPath, (Join-Path $patchers 'LoadTimeProfiler.dll'))
$managerCopyPath = $null
if ($ConfigManagerAssemblyPath) {
    $managerCopyPath = Join-Path $plugins 'ConfigManager.dll'
    [IO.File]::Copy($ConfigManagerAssemblyPath, $managerCopyPath)
}

$managed = Join-Path $game ($gameName + '_Data/Managed')
$compiler = Join-Path $properties.MSBuildToolsPath 'Roslyn/bincore/csc.dll'
$probePath = Join-Path $plugins 'LoadTimeProfiler.UnitySmokeProbe.dll'
$references = @(
    (Join-Path $managed 'mscorlib.dll'),
    (Join-Path $managed 'System.dll'),
    (Join-Path $managed 'System.Core.dll'),
    (Join-Path $managed 'netstandard.dll'),
    (Join-Path $core 'BepInEx.dll'),
    (Join-Path $core '0Harmony.dll'),
    (Join-Path $managed 'UnityEngine.dll'),
    (Join-Path $managed 'UnityEngine.CoreModule.dll')
)
$compilerArguments = @('-nologo', '-noconfig', '-nostdlib+', '-target:library', '-platform:x64', '-optimize+', "-out:$probePath")
$compilerArguments += $references | ForEach-Object { "-reference:$_" }
$compilerArguments += Join-Path $PSScriptRoot 'UnitySmokeProbe.cs'
& dotnet $compiler @compilerArguments
if ($LASTEXITCODE -ne 0) { throw 'Unity smoke probe compilation failed.' }

$utf8 = New-Object Text.UTF8Encoding($false)
if ($ShutUpConflictFixture) {
    $fixtureSourcePath = Join-Path $scratch 'ShutUpIdentityFixture.cs'
    $fixtureAssemblyPath = Join-Path $patchers 'ShutUp.dll'
    # Name-only conflict detection is the product contract. This fixture has
    # no log patches, and must not be mistaken for the original ShutUp mod.
    $fixtureSource = @'
using System.Collections.Generic;
using Mono.Cecil;
public static class ShutUpIdentityFixture
{
    public static IEnumerable<string> TargetDLLs { get { return new string[0]; } }
    public static void Initialize() { }
    public static void Patch(AssemblyDefinition assembly) { }
}
'@
    [IO.File]::WriteAllText($fixtureSourcePath, $fixtureSource, $utf8)
    $fixtureArguments = @('-nologo', '-noconfig', '-nostdlib+', '-target:library', '-platform:x64', '-optimize+', "-out:$fixtureAssemblyPath")
    $fixtureArguments += $references | ForEach-Object { "-reference:$_" }
    $fixtureArguments += "-reference:$(Join-Path $core 'Mono.Cecil.dll')"
    $fixtureArguments += $fixtureSourcePath
    & dotnet $compiler @fixtureArguments
    if ($LASTEXITCODE -ne 0) { throw 'ShutUp identity fixture compilation failed.' }
}
$bepConfig = @'
[Logging]
UnityLogListening = true
LogConsoleToUnityLog = false
[Logging.Console]
Enabled = false
[Logging.Disk]
Enabled = true
AppendLog = false
WriteUnityLog = true
LogLevels = All
[Preloader]
DumpAssemblies = false
LoadDumpedAssemblies = false
'@
[IO.File]::WriteAllText((Join-Path $config 'BepInEx.cfg'), $bepConfig, $utf8)
# The patcher must see the previous session before Chainloader opens the new log.
$previousLog = [IO.File]::Open((Join-Path $bepRoot 'LogOutput.log'), 'CreateNew', 'Write', 'None')
try {
    $marker = $utf8.GetBytes('previous smoke session')
    $previousLog.Write($marker, 0, $marker.Length)
} finally { $previousLog.Dispose() }
$profiling = if ($DisableStartupFeatures -or $DisableProfiling) { 'Off' }
    elseif ($BasicProfiling) { 'Basic' }
    elseif ($DetailedProfiling) { 'Detailed' }
    else { 'Standard' }
$experiments = if ($DisableStartupFeatures) { 'None' } else { 'HarmonyBatching, ObjectNames, LocalSpawn, LocalTerrain' }
# Omit default-valued keys to check how the patcher fills a partial cfg.
$profilingLine = if ($profiling -eq 'Standard') { '' } else { "Profiling = $profiling" }
$experimentsLine = if ($DisableStartupFeatures) { 'ExperimentalOptimizations = None' } else { '' }
$connectionTimeout = if ($DisableStartupFeatures -or $DedicatedRuntime) { '0' } else { '120' }
$autoReloadEnabled = if ($EnableConfigAutoReload) { 'true' } else { 'false' }
$filterLine = if ($DisableLogFiltering) { 'LogFilteringEnabled = false' } else { '' }
$backupLine = if ($DisableLogOutputBackup) { 'LogOutputBackupEnabled = false' } else { '' }
# Keep Logging.Mods first so misplaced appends at EOF cannot pass the check.
$productConfig = @"
[Logging.Mods]
# Mod: User label for B
sighsorry.LoadTimeProfiler.SmokeB = Errors, Warnings, Information, Debug
sighsorry.LoadTimeProfiler.SavedUnloaded = None
sighsorry.LoadTimeProfiler.SmokeA = Errors, Warnings
# End of saved overrides

[General]
$filterLine
$backupLine
$profilingLine
$experimentsLine
ConfigAutoReloadEnabled = $autoReloadEnabled
# Keep my timeout note
TimeoutProtectionSeconds = $connectionTimeout
"@
[IO.File]::WriteAllText((Join-Path $config 'sighsorry.LoadTimeProfiler.cfg'), $productConfig, $utf8)
$doorstopConfigPath = Join-Path $game 'doorstop_config.ini'
$doorstopConfig = [IO.File]::ReadAllText($doorstopConfigPath)
$doorstopConfig = [regex]::Replace($doorstopConfig, '(?m)^target_assembly\s*=.*$', ('target_assembly=' + $preloaderPath))
[IO.File]::WriteAllText($doorstopConfigPath, $doorstopConfig, $utf8)

$launchArguments = @('-batchmode', '-nographics', '-nosound', '-savedir', $saves, '-logFile', (Join-Path $scratch 'Player.log'), '--doorstop-target-assembly', $preloaderPath)
$plan = [ordered]@{
    Executable = $temporaryExecutable
    Arguments = $launchArguments
    WorkingDirectory = $game
    BepInExRoot = $bepRoot
    ProductAssembly = $AssemblyPath
    ProductSha256 = (Get-FileHash -LiteralPath (Join-Path $patchers 'LoadTimeProfiler.dll') -Algorithm SHA256).Hash
    ProductConfig = Join-Path $config 'sighsorry.LoadTimeProfiler.cfg'
    ConfigManagerAssembly = $ConfigManagerAssemblyPath
    ConfigManagerSha256 = $(if ($managerCopyPath) { (Get-FileHash -LiteralPath $managerCopyPath -Algorithm SHA256).Hash } else { $null })
    Profiling = $profiling
    ExperimentalOptimizations = $experiments
    TimeoutProtectionSeconds = [int]$connectionTimeout
    ConfigAutoReloadEnabled = [bool]$EnableConfigAutoReload
    LogFilteringEnabled = !$DisableLogFiltering
    LogOutputBackupEnabled = !$DisableLogOutputBackup
    ShutUpConflictFixture = [bool]$ShutUpConflictFixture
    ConflictScope = $(if ($ShutUpConflictFixture) { 'No-op assembly identity fixture, not the original ShutUp mod' } else { 'No conflict fixture' })
    TimeoutSeconds = $TimeoutSeconds
    Mode = $(if ($DedicatedRuntime) { 'actual dedicated runtime; probe guards prevent platform login/world/network startup' } else { 'headless client, not dedicated server' })
    LoaderDirectory = $LoaderDirectory
}
[IO.File]::WriteAllText((Join-Path $scratch 'launch-plan.json'), ($plan | ConvertTo-Json -Depth 4), $utf8)
if ($PrepareOnly) { Write-Host 'Prepared and inspected only; no Valheim process launched.'; return }

$start = New-Object Diagnostics.ProcessStartInfo
$start.FileName = $temporaryExecutable
$start.WorkingDirectory = $game
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$start.Arguments = ($launchArguments | ForEach-Object {
    if ($_.Contains('"') -or $_.EndsWith('\')) { throw 'Unexpected unsafe process argument.' }
    '"' + $_ + '"'
}) -join ' '
foreach ($key in @($start.EnvironmentVariables.Keys)) {
    if ($key.StartsWith('DOORSTOP_', [StringComparison]::OrdinalIgnoreCase) -or $key -eq 'MONO_PATH' -or $key -eq 'MONO_ENV_OPTIONS') {
        $start.EnvironmentVariables.Remove($key)
    }
}
$start.EnvironmentVariables['LOADTIMEPROFILER_SMOKE_ROOT'] = $bepRoot
$start.EnvironmentVariables['LOADTIMEPROFILER_SMOKE_PROFILING'] = $profiling
$start.EnvironmentVariables['LOADTIMEPROFILER_SMOKE_EXPERIMENTS'] = $experiments
$start.EnvironmentVariables['LOADTIMEPROFILER_SMOKE_TIMEOUT'] = $connectionTimeout
$start.EnvironmentVariables['LOADTIMEPROFILER_SMOKE_LOG_FILTER'] = if ($DisableLogFiltering) { 'disabled' } else { 'enabled' }
$start.EnvironmentVariables['LOADTIMEPROFILER_SMOKE_BACKUP'] = if ($DisableLogOutputBackup) { 'disabled' } else { 'enabled' }
$start.EnvironmentVariables['LOADTIMEPROFILER_SMOKE_AUTO_RELOAD'] = if ($EnableConfigAutoReload) { 'enabled' } else { 'disabled' }
$start.EnvironmentVariables['LOADTIMEPROFILER_SMOKE_DEDICATED'] = if ($DedicatedRuntime) { 'enabled' } else { 'disabled' }
$start.EnvironmentVariables['LOADTIMEPROFILER_SMOKE_SHUTUP_FIXTURE'] = if ($ShutUpConflictFixture) { 'enabled' } else { 'disabled' }
if ($managerCopyPath) {
    $start.EnvironmentVariables['LOADTIMEPROFILER_SMOKE_CONFIG_MANAGER'] = $managerCopyPath
} else {
    $start.EnvironmentVariables.Remove('LOADTIMEPROFILER_SMOKE_CONFIG_MANAGER')
}
$process = New-Object Diagnostics.Process
$process.StartInfo = $start
$started = $false
try {
    if (!$process.Start()) { throw 'Could not launch the isolated Valheim process.' }
    $started = $true
    Write-Host "Launched isolated native smoke PID $($process.Id). DedicatedRuntime=$DedicatedRuntime"
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while (!$process.WaitForExit(1000)) {
        if ([DateTime]::UtcNow -ge $deadline) {
            $process.Kill()
            $process.WaitForExit(5000) | Out-Null
            throw "Native smoke timed out; terminated only owned PID $($process.Id). Artifacts: $scratch"
        }
    }
    # Persist the actual owned native process exit before any result parsing.
    [IO.File]::WriteAllText((Join-Path $scratch 'process-exit-code.txt'), [string]$process.ExitCode, $utf8)
    Write-Host "Native process exit code: $($process.ExitCode)"
    $resultPath = Join-Path $bepRoot 'UnitySmokeResult.txt'
    if (!(Test-Path -LiteralPath $resultPath)) { throw "Probe did not produce a result. Exit=$($process.ExitCode); inspect $scratch" }
    Copy-Item -LiteralPath $resultPath -Destination (Join-Path $scratch 'UnitySmokeResult.txt')
    $results = [IO.File]::ReadAllText($resultPath)
    Write-Host $results
    if ($process.ExitCode -ne 0 -or $results -notmatch '(?m)^STATUS=PASS\r?$') {
        throw "Native Unity smoke failed. Exit=$($process.ExitCode); inspect $scratch"
    }
    Write-Host "Native smoke passed. DedicatedRuntime=$DedicatedRuntime. No server-world or multiplayer validation."
    [IO.File]::WriteAllText((Join-Path $scratch 'runner-status.txt'), 'PASS; native process exit=0; runner completed successfully', $utf8)
}
finally {
    if ($started -and !$process.HasExited) {
        $process.Kill()
        $process.WaitForExit(5000) | Out-Null
    }
    $process.Dispose()
}
} finally { Exit-ValheimScenario -Session $session }
