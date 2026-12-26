# Isolate the terrain implementation from other workers' builds and the game.
param([switch]$KeepArtifacts)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'TestWorkspace.ps1')
$run = New-ValheimTestWorkspace -Prefix 'LoadTimeProfiler-terrain-' -KeepArtifacts:$KeepArtifacts
$compilerOutput = @()
try {
    $props = & dotnet msbuild "$PSScriptRoot/../LoadTimeProfiler.csproj" -nologo '-getProperty:BepInExPath,CorlibPath'
    if ($LASTEXITCODE) { throw 'Could not locate game references.' }
    $paths = ($props -join [Environment]::NewLine | ConvertFrom-Json).Properties
    $core = Join-Path $paths.BepInExPath 'core'
    $managed = $paths.CorlibPath
    $fx = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies/Microsoft/Framework/.NETFramework/v4.8'
    $sdk = (& dotnet --version).Trim()
    $compiler = Join-Path (Split-Path (Get-Command dotnet).Source) "sdk/$sdk/Roslyn/bincore/csc.dll"
    $exe = Join-Path $run.Path 'TerrainChecks.exe'
    $refs = @("$fx/mscorlib.dll","$fx/System.dll","$fx/System.Core.dll","$fx/Facades/netstandard.dll",
        "$core/0Harmony.dll","$core/BepInEx.dll","$managed/assembly_valheim.dll","$managed/assembly_guiutils.dll",
        "ValheimUtils=$managed/assembly_utils.dll","$managed/UnityEngine.dll","$managed/UnityEngine.CoreModule.dll")
    $argsCompile = @('-nologo','-noconfig','-nostdlib+','-nullable:enable','-platform:x64','-optimize+',"-out:$exe")
    $argsCompile += $refs | ForEach-Object { "-reference:$_" }
    & dotnet $compiler @argsCompile "$PSScriptRoot/../LocalTerrain.cs" "$PSScriptRoot/TerrainChecks.cs" |
        Tee-Object -Variable compilerOutput
    if ($LASTEXITCODE) { throw 'Terrain harness compilation failed.' }
    # HarmonyX needs desktop .NET Framework for the original lake method IL.
    [IO.File]::WriteAllText("$exe.config", '<configuration><runtime><loadFromRemoteSources enabled="true" /></runtime></configuration>')
    & $exe $core $managed 2>&1 | Tee-Object -FilePath (Join-Path $run.Path stdout.txt)
    if ($LASTEXITCODE) { throw "Terrain checks failed with code $LASTEXITCODE." }
    $run.Failure = $null
} catch {
    $run.Failure = (@($_.Exception.Message,$_.ScriptStackTrace) + @($compilerOutput)) -join [Environment]::NewLine
    throw
} finally {
    Close-ValheimTestWorkspace $run
}
