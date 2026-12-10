param(
    [Parameter(Mandatory=$true)][string]$OutputDir,
    [string]$GameDir = $env:OW_GAME_DIR,
    [string]$OwmlDir = $env:OWML_DIR
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $OutputDir) { throw 'Choose a new output directory.' }
$managed = Join-Path $GameDir 'OuterWilds_Data/Managed'
$references = @('Assembly-CSharp.dll', 'netstandard.dll', 'UnityEngine.CoreModule.dll',
    'UnityEngine.PhysicsModule.dll', 'UnityEngine.InputModule.dll', 'UnityEngine.UIModule.dll',
    'UnityEngine.UI.dll', 'Unity.InputSystem.dll') | ForEach-Object { "/reference:$(Join-Path $managed $_)" }
$references += @('OWML.ModHelper.dll', 'OWML.Common.dll', 'OWML.Abstractions.dll') |
    ForEach-Object { "/reference:$(Join-Path $OwmlDir $_)" }
$output = New-Item -ItemType Directory -Path $OutputDir
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
& $compiler /nologo /target:library "/out:$($output.FullName)/LandingBench.dll" $references (Join-Path $PSScriptRoot 'fixtures/LandingBench.cs')
if ($LASTEXITCODE -ne 0) { throw 'Benchmark compilation failed.' }
$manifest = @{
    filename = 'LandingBench.dll'
    name = 'Selected landing benchmark'
    author = 'Local'
    uniqueName = 'Local.LandingBench'
    version = '0.1.0'
    owmlVersion = '2.16.2'
    dependencies = @('Local.CameraInput')
}
[IO.File]::WriteAllText((Join-Path $output.FullName 'manifest.json'), ($manifest | ConvertTo-Json))
