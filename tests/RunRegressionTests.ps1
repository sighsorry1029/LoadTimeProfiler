<#
Build and exercise the real DLL in an isolated .NET Framework process.
Requires the same local Valheim/BepInEx references as the main project and
the .NET Framework 4.8 targeting pack. Does not launch or deploy to the game.

Examples:
  ./tests/RunRegressionTests.ps1
  ./tests/RunRegressionTests.ps1 -Configuration Release
  ./tests/RunRegressionTests.ps1 -AssemblyPath C:/path/to/baseline/LoadTimeProfiler.dll
#>
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [string]$AssemblyPath,
    [switch]$KeepArtifacts
)

$ErrorActionPreference = 'Stop'
$projectPath = Join-Path $PSScriptRoot '../LoadTimeProfiler.csproj'
. (Join-Path $PSScriptRoot 'TestWorkspace.ps1')
$testRun = New-ValheimTestWorkspace -Prefix 'LoadTimeProfiler-tests-' -KeepArtifacts:$KeepArtifacts
$testDirectory = $testRun.Path
$compilerOutput = @()
try {

    $propertyJson = & dotnet msbuild $projectPath -nologo '-getProperty:BepInExPath,CorlibPath'
    if ($LASTEXITCODE -ne 0) { throw 'Could not evaluate project references.' }
    $referencePaths = ($propertyJson -join [Environment]::NewLine | ConvertFrom-Json).Properties

    $expectedBuild = $Configuration
    if ($AssemblyPath -and !$PSBoundParameters.ContainsKey('Configuration')) { $expectedBuild = 'Auto' }
    if (-not $AssemblyPath) {
        & dotnet msbuild $projectPath -nologo -t:Rebuild "-p:Configuration=$Configuration" '-p:CopyOutputDLLPath=' '-p:SkipReleasePackage=true' "-p:OutputPath=$testDirectory/bin/" "-p:IntermediateOutputPath=$testDirectory/obj/" -v:minimal
        if ($LASTEXITCODE -ne 0) { throw 'Product build failed.' }
        $AssemblyPath = Join-Path $testDirectory 'bin/LoadTimeProfiler.dll'
    }
    $AssemblyPath = (Resolve-Path -LiteralPath $AssemblyPath).Path

    $frameworkReferences = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies/Microsoft/Framework/.NETFramework/v4.8'
    $bepInExCore = Join-Path $referencePaths.BepInExPath 'core'
    $sdkVersion = (& dotnet --version).Trim()
    $compiler = Join-Path (Split-Path (Get-Command dotnet).Source) "sdk/$sdkVersion/Roslyn/bincore/csc.dll"
    $executable = Join-Path $testDirectory 'RegressionTests.exe'
    $references = @(
        (Join-Path $frameworkReferences 'mscorlib.dll'),
        (Join-Path $frameworkReferences 'System.dll'),
        (Join-Path $frameworkReferences 'System.Core.dll'),
        (Join-Path $frameworkReferences 'Facades/netstandard.dll'),
        (Join-Path $bepInExCore 'BepInEx.dll'),
        (Join-Path $bepInExCore '0Harmony.dll'),
        (Join-Path $referencePaths.CorlibPath 'assembly_valheim.dll'),
        (Join-Path $referencePaths.CorlibPath 'assembly_guiutils.dll'),
        (Join-Path $referencePaths.CorlibPath 'UnityEngine.dll'),
        (Join-Path $referencePaths.CorlibPath 'UnityEngine.CoreModule.dll')
    )
    $compilerArguments = @('-nologo', '-noconfig', '-nostdlib+', '-target:exe', '-platform:x64', '-optimize+', "-out:$executable")
    $compilerArguments += $references | ForEach-Object { "-reference:$_" }
    $compilerArguments += Join-Path $PSScriptRoot 'RegressionTests.cs'
    $compilerArguments += Join-Path $PSScriptRoot 'TypeLookupTests.cs'
    $compilerArguments += Join-Path $PSScriptRoot 'MenuBindTests.cs'
    & dotnet $compiler @compilerArguments | Tee-Object -Variable compilerOutput
    if ($LASTEXITCODE -ne 0) { throw 'Regression harness compilation failed.' }

    # Downloaded BepInEx dependencies may retain a zone marker. This applies only
    # to the disposable test executable; no game or machine configuration changes.
    [IO.File]::WriteAllText("$executable.config", '<configuration><runtime><loadFromRemoteSources enabled="true" /></runtime></configuration>')
    & $executable $AssemblyPath $bepInExCore $referencePaths.CorlibPath $testDirectory $expectedBuild 2>&1 | Tee-Object -FilePath (Join-Path $testRun.Path stdout.txt)
    if ($LASTEXITCODE -ne 0) { throw 'Regression tests failed. See individual failures above.' }
    $testRun.Failure = $null
} catch {
    $testRun.Failure = (@($_.Exception.Message, $_.ScriptStackTrace) + @($compilerOutput)) -join [Environment]::NewLine
    throw
} finally {
    Close-ValheimTestWorkspace $testRun
}
