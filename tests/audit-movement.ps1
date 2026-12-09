param([string]$AssemblyPath,[string]$ReportPath,[switch]$CheckScreenOutput)
$ErrorActionPreference = 'Stop'
$loader = (Resolve-Path -LiteralPath $env:OWML_DIR).Path
$mod = Join-Path $PSScriptRoot '终版.dll'
if($AssemblyPath){$mod=(Resolve-Path -LiteralPath $AssemblyPath).Path}
if(!$ReportPath){$ReportPath=Join-Path $PSScriptRoot '终版移动调用核对.json'}
$cecil = Join-Path $loader 'Mono.Cecil.dll'
Add-Type -Path $cecil
$assembly = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($mod)
$islandTypeName = 'LocalOuterWildsControl.IslandSeparation'
$islandUpdate = "System.Void ${islandTypeName}::FixedUpdate()"
$islandForce = 'System.Void OWRigidbody::AddAcceleration(UnityEngine.Vector3)'
# Pin the existing component's IL, including Bind() and its receiving body, independently of DLL metadata tokens.
$expectedIslandIL = 'A688ACC1FADAB3F4D3C74E18B19B851E4CB24D5B41434ADC9EB2BC48BFD4503D'
$islandType = $assembly.MainModule.GetType($islandTypeName)
$islandRows = foreach ($method in $islandType.Methods | Sort-Object FullName) {
    $method.FullName
    foreach ($local in $method.Body.Variables) { $local.VariableType.FullName }
    foreach ($instruction in $method.Body.Instructions) { $instruction.ToString() }
}
$hasher = [Security.Cryptography.SHA256]::Create()
try {
    $islandIL = [BitConverter]::ToString($hasher.ComputeHash([Text.Encoding]::UTF8.GetBytes(($islandRows -join [char]10)))).Replace('-', '')
} finally { $hasher.Dispose() }
$roots = @('PinSurface','BeginApproach','UpdateApproach','BeginShipPoint','UpdateShipPoint','ReadApproachJets','SelectVisible','FlyToSelection','BeginCabin','UpdateCabin','FlowUpdate','OverrideMove','Face','QueueMouseDelta','StartPath','SmoothTurnRate','UpdateViewTurn','BeginViewTurn','ConnectedToSelection','WalkingAxes','ViewMouseAxes','DirectWalkingFloor','BeginInteraction','UpdateInteraction','LandingView','QueueKey','CanInspectFocus','PlanetTick','AllowNativeCruise','SurveyRoute','PublishRoute','ApplyAltitudeInput','OverrideTranslation','OverrideRotation','FixedUpdate')
$internal = @{}
foreach ($type in $assembly.MainModule.GetTypes()) {
    foreach ($method in $type.Methods) { $internal[$method.FullName] = $method }
}
$pending = New-Object 'System.Collections.Generic.Stack[object]'
$movementTypes = @('CameraInput','LocalFlight','PointNavigation','WalkingGround','AirMotion','SurvivalControl','SignalscopeAssist')
foreach ($method in $internal.Values) {
    # Unity schedules the island's own update independently. A call into it from a control method must still fail.
    if ($method.FullName -cne $islandUpdate -and ($method.Name -in $roots -or $method.DeclaringType.Name -in $movementTypes)) {
        $pending.Push($method)
    }
}
foreach ($root in $roots) { if (!($internal.Values | Where-Object Name -eq $root)) { throw "Unresolved root $root" } }
$seen = @{}
$writes = '::(WarpTo\w*|Set(?:World|Local|Relative)?(?:Position|Rotation|PositionAndRotation|Velocity|AngularVelocity)|SetPositionAndVelocity|MovePosition|MoveRotation|Add(?:Relative|Explosion)?(?:Force|Torque|Acceleration|AngularAcceleration|Impulse|VelocityChange)\w*|Apply(?:Force|Torque|Impulse|Acceleration)\w*|Set(?:Kinematic)?Target|set_(position|localPosition|rotation|localRotation|eulerAngles|localEulerAngles|velocity|linearVelocity|angularVelocity))\('
$writes += '|(?:UnityEngine\.Transform::(?:Translate|Rotate|RotateAround|LookAt|SetParent)|(?:UnityEngine\.Rigidbody|OWRigidbody|KinematicRigidbody)::Move)\('
while ($pending.Count) {
    $method = $pending.Pop()
    if ($seen.ContainsKey($method.FullName)) { continue }
    $seen[$method.FullName] = $true
    if (!$method.HasBody) { continue }
    foreach ($op in $method.Body.Instructions) {
        if ($op.Operand -isnot [Mono.Cecil.MethodReference]) { continue }
        $name = $op.Operand.FullName
        if ($internal.ContainsKey($name)) { $pending.Push($internal[$name]) }
    }
}
$physicalCalls = @(foreach ($method in $internal.Values) {
    if ($method.HasBody) {
        foreach ($op in $method.Body.Instructions) {
            if ($op.Operand -is [Mono.Cecil.MethodReference] -and $op.Operand.FullName -match $writes) {
                $registered = $islandIL -ceq $expectedIslandIL -and $method.FullName -ceq $islandUpdate -and
                              $op.OpCode.Name -ceq 'callvirt' -and $op.Operand.FullName -ceq $islandForce -and
                              $op.Operand.DeclaringType.Scope.Name -ceq 'Assembly-CSharp'
                [pscustomobject]@{caller=$method.FullName; target=$op.Operand.FullName; offset=$op.Offset; registered=$registered}
            }
        }
    }
})
$approved = @($physicalCalls | Where-Object registered -eq $true)
$wholeAssembly = @($physicalCalls | Where-Object registered -eq $false)
$bad = @($physicalCalls | Where-Object { $seen.ContainsKey($_.caller) })
$report = [ordered]@{root=$roots; movementRootTypes=$movementTypes; methods=$seen.Count; reachable=@($seen.Keys | Sort-Object); forbiddenCalls=$bad; assemblyMethods=$internal.Count; assemblyDirectWrites=$wholeAssembly; assemblyPhysicsCallCount=$physicalCalls.Count; sha256=[BitConverter]::ToString(([Security.Cryptography.SHA256]::Create()).ComputeHash([IO.File]::ReadAllBytes($mod))).Replace('-','')}
$report.islandSeparation = [ordered]@{
    fixedBody='StatueIsland_Body'; yieldingBody='BrambleIsland_Body'; expectedILSha256=$expectedIslandIL
    actualILSha256=$islandIL; registeredCalls=$approved
}
if ($CheckScreenOutput) {
    $unexpected = @()
    $freezeCalls = @()
    $textureCount = 0
    foreach ($method in $internal.Values) {
        $freeze = $method.FullName -ceq 'System.Void LocalOuterWildsControl.CapturePause::OnGUI()'
        if ($method.Name -ceq 'DrawRouteWarning' -or ($method.Name -ceq 'OnGUI' -and !$freeze)) {
            $unexpected += $method.FullName
        }
        if (!$method.HasBody) { continue }
        foreach ($op in $method.Body.Instructions) {
            if ($op.Operand -isnot [Mono.Cecil.MethodReference]) { continue }
            $ref = $op.Operand
            $owner = $ref.DeclaringType.FullName
            if ($owner -match '^UnityEngine\.GUI') {
                if ($freeze -and $owner -ceq 'UnityEngine.GUI') {
                    if ($ref.Name -cin 'get_depth','set_depth','get_color','set_color') {
                        $freezeCalls += $ref.Name
                        continue
                    }
                    if ($ref.Name -ceq 'DrawTexture' -and $ref.Parameters.Count -eq 4) {
                        # The two arguments after heldFrame are the scaling mode and alphaBlend.
                        $texture = $op.Previous.Previous.Previous
                        if ($texture.OpCode.Name -ceq 'ldfld' -and $texture.Operand.FullName -ceq 'UnityEngine.Texture2D LocalOuterWildsControl.CapturePause::heldFrame') {
                            $textureCount++
                            $freezeCalls += $ref.Name
                            continue
                        }
                    }
                }
            } elseif ($ref.Name -notmatch '^(?:set_text|SetText(?:Format)?|PostNotification|PinNotification|AddScreenPrompt|AddPrompt|SetPromptText)$' -and
                      $owner -notmatch '^UnityEngine\.(?:GL|Gizmos|UIElements\.(?:Label|TextElement))$' -and
                      $ref.FullName -notmatch '(?:ScreenPrompt|NotificationData)::\.ctor\(' -and
                      $ref.FullName -notmatch 'UnityEngine\.(?:Graphics::Draw|Debug::Draw|GameObject::AddComponent<(?:TMPro\.|UnityEngine\.(?:UI\.|TextMesh|GUI)))') {
                continue
            }
            $unexpected += "$($method.FullName) -> $($ref.FullName)"
        }
    }
    $report.screenOutput = [ordered]@{forbidden=$unexpected; freezeGuiCalls=$freezeCalls; heldFrameDrawCount=$textureCount}
}
[IO.File]::WriteAllText($ReportPath, ($report | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding($false)))
if ($bad.Count -or $wholeAssembly.Count) { throw 'Direct movement call reached' }
if ($approved.Count -ne 1) { throw 'Expected exactly one registered island separation call' }
if ($CheckScreenOutput -and ($unexpected.Count -or $textureCount -ne 1)) { throw 'Unexpected screen output' }
$report | ConvertTo-Json -Compress
