param([switch]$KeepArtifacts)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'TestWorkspace.ps1')
$run = New-ValheimTestWorkspace -Prefix 'LoadTimeProfiler-listeners-' -KeepArtifacts:$KeepArtifacts
try {
    $project = Join-Path $PSScriptRoot '../LoadTimeProfiler.csproj'
    $paths = (& dotnet msbuild $project -nologo '-getProperty:BepInExPath,CorlibPath' | ConvertFrom-Json).Properties
    if ($LASTEXITCODE) { throw 'Cannot determine BepInEx path.' }
    $core = (Resolve-Path (Join-Path $paths.BepInExPath 'core')).Path
    $fx = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies/Microsoft/Framework/.NETFramework/v4.8'
    $sdk = (& dotnet --version).Trim()
    $csc = Join-Path (Split-Path (Get-Command dotnet).Source) "sdk/$sdk/Roslyn/bincore/csc.dll"
    $exe = Join-Path $run.Path 'ConfigListenerTests.exe'
    $references = @("$fx/mscorlib.dll", "$fx/System.dll", "$fx/System.Core.dll", "$fx/Facades/netstandard.dll",
        "$core/0Harmony.dll", "$core/BepInEx.dll")
    $compilerArgs = @('-nologo','-noconfig','-nostdlib+','-nullable:enable','-target:exe','-platform:x64','-optimize+',"-out:$exe")
    $compilerArgs += $references | ForEach-Object { "-reference:$_" }
    & dotnet $csc @compilerArgs "$PSScriptRoot/../ConfigListenerIndex.cs" "$PSScriptRoot/ConfigListenerTests.cs"
    if ($LASTEXITCODE) { throw 'Config listener harness compilation failed.' }
    [IO.File]::WriteAllText("$exe.config", '<configuration><runtime><loadFromRemoteSources enabled="true" /></runtime></configuration>')
    & $exe $core $paths.CorlibPath $run.Path 2>&1 | Tee-Object -FilePath (Join-Path $run.Path 'stdout.txt')
    if ($LASTEXITCODE) { throw 'Config listener tests failed.' }
    $run.Failure = $null
} catch {
    $run.Failure = $_.Exception.Message
    throw
} finally {
    Close-ValheimTestWorkspace $run
}
