param(
    [Parameter(Mandatory=$true)][switch]$CompileOnly,
    [Parameter(Mandatory=$true)][string]$OutputDll,
    [string]$GameDir = $env:OW_GAME_DIR,
    [string]$OwmlDir = $env:OWML_DIR
)
$ErrorActionPreference = 'Stop'
if (-not $CompileOnly -or !$GameDir -or !$OwmlDir) { throw 'Supply -CompileOnly, -OutputDll, OW_GAME_DIR and OWML_DIR.' }
if (Test-Path -LiteralPath $OutputDll) { throw 'Choose a new output file. This build does not overwrite existing files.' }
$workDir = $PSScriptRoot
$managed = Join-Path $GameDir 'OuterWilds_Data/Managed'
$ow = $OwmlDir
$refs=@(
    'Assembly-CSharp.dll','netstandard.dll','Unity.InputSystem.dll','UnityEngine.CoreModule.dll',
    'UnityEngine.IMGUIModule.dll','UnityEngine.PhysicsModule.dll','UnityEngine.UI.dll','UnityEngine.UIModule.dll',
    'UnityEngine.TextRenderingModule.dll','UnityEngine.AnimationModule.dll','UnityEngine.AudioModule.dll','UnityEngine.InputLegacyModule.dll','UnityEngine.InputModule.dll',
    'UnityEngine.JSONSerializeModule.dll','UnityEngine.ImageConversionModule.dll'
) | ForEach-Object { "/reference:$(Join-Path $managed $_)" }
$refs+=@('OWML.ModHelper.dll','OWML.Common.dll','OWML.Abstractions.dll','0Harmony.dll','Newtonsoft.Json.dll') |
    ForEach-Object { "/reference:$(Join-Path $ow $_)" }
$sources=@(
    'CameraInput.cs','PointNavigation.cs','Approach.cs','LandingScreen.cs','OutdoorLeapRules.cs','ApproachTerrain.cs','ApproachGeometry.cs','WalkingGround.cs','DirectedJump.cs','ObservationWatch.cs','ContinuousWalk.cs','ExploreNavigation.cs','SurfaceTrail.cs',
    'KnownBodies.cs','KnownBodyNames.cs','ShoreSurvey.cs','FootingSurvey.cs','AirMotion.cs','LocalFlight.cs','PlanetLanding.cs','SelectedFlight.cs','SelectedApproachMppi.cs','ApproachMppi.cs','ShipAltitudeHold.cs','CapturePause.cs','TransitionProof.cs','ShipLogRecordingClock.cs',
    'FlightSafety.cs','FlightRules.cs','ScoutBindings.cs','SurvivalMath.cs','SurvivalControl.cs','NearbyInteractions.cs','NearbyRefreshSchedule.cs','NomaiTextVisibility.cs','VisitedSpace.cs','VisitedRoute.cs','PlanetAtlas.cs','TerrainMap.cs','SignalscopeAssist.cs','MasterAudioCapture.cs','IslandSeparation.cs'
) | ForEach-Object { Join-Path $workDir $_ }
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$python = if ($env:OW_BUILD_PYTHON) { $env:OW_BUILD_PYTHON } else { 'python' }
$mesh = [IO.Path]::GetTempFileName()
try {
    & $python (Join-Path $PSScriptRoot 'read_landing_screen.py') $GameDir $mesh
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the landing display from the installed game.' }
    & $compiler /nologo /unsafe /target:library "/out:$OutputDll" "/resource:$mesh,LandingScreenUV" $refs $sources
    if ($LASTEXITCODE -ne 0) { throw 'Mod compilation failed.' }
} finally {
    Remove-Item -LiteralPath $mesh
}
