# Run on Windows x64 with the Native AOT toolchain from the engine checkout.
[CmdletBinding()]
param([long]$MaxExecutableBytes = 1900000)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$project = Join-Path $PSScriptRoot 'Bench.OptionalGameplay'
$out = Join-Path $PSScriptRoot '../../work/optional-ci'
$report = Join-Path $out 'report.json'
New-Item -ItemType Directory -Force -Path $out | Out-Null
dotnet publish $project -c Release -r win-x64 --self-contained -o $out
if ($LASTEXITCODE) { throw 'Optional gameplay publish failed' }
$exe = Join-Path $out 'Bench.OptionalGameplay.exe'
$metrics = & $exe
if ($LASTEXITCODE -or $metrics -notmatch 'allocatedBytes=0 ') { throw "Host check failed $metrics" }

$map = Join-Path $project 'obj/Release/net11.0/win-x64/native/Bench.OptionalGameplay.map.xml'
[xml]$document = Get-Content -LiteralPath $map -Raw
$nodes = $document.ObjectNodes.ChildNodes
$methods = @($nodes | Where-Object { $_.LocalName -eq 'MethodCode' })
if (-not ($methods.Name -match 'Smoke_Hosting_GameHost__Initialize') -or
    -not ($methods.Name -match 'Smoke_Hosting_GameHost__StepFrame')) {
    throw 'Missing host control symbol. Check the map format before trusting this test.'
}
$features = @(
    'StaminaPool', 'DodgeController', 'Vitality', 'SurfaceSwimming', 'SwimmingProfile',
    'VehicleExit', 'VehicleExitGeometry', 'AimSwaySampler', 'GridNavMeshStreamer', 'HeightmapDecoder',
    'FirearmCycle', 'SteadyAimController', 'WeaponBracingController', 'ContainerAccessController',
    'VehicleDeformationLattice', 'VehiclePartDebris', 'TopographicRadioAttenuation',
    'RadioSignalQuality', 'DischargeResult', 'SteadyAimState', 'WeaponBraceState',
    'InventoryContainerTier', 'ContainerAccessPhase', 'ContainerAccessProfile', 'ContainerAccessState',
    'ShallowWaterDrag', 'RegionalPopulation', 'TerrainTraversalRules', 'MovementStance', 'StanceProfile'
)
$pattern = 'Smoke_(GameFramework|Assets)_Smoke_\w+_(' + ($features -join '|') + ')(_|$|[^a-zA-Z0-9])'
$unexpected = @($nodes.Name -match $pattern)
$byType = @{}
foreach ($method in $methods) {
    if ($method.Name -match '^(Smoke_.*?__)[^_].*') {
        $owner = $Matches[1].TrimEnd('_')
        $byType[$owner] += [long]$method.Length
    }
}
$bytes = (Get-Item -LiteralPath $exe).Length
$result = [ordered]@{
    sdk = (dotnet --version)
    rid = 'win-x64'
    executableBytes = $bytes
    budgetBytes = $MaxExecutableBytes
    methodCount = $methods.Count
    nativeMethodBytes = ($methods | Measure-Object -Property Length -Sum).Sum
    largestEngineTypes = @($byType.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 20 Key, Value)
    workload = $metrics
    unexpectedSymbols = $unexpected
}
$result | ConvertTo-Json | Set-Content -LiteralPath $report
Get-Content -LiteralPath $report
if ($unexpected.Count) { throw 'Unused gameplay symbols survived trimming' }
if ($bytes -gt $MaxExecutableBytes) { throw 'Review the native size increase before changing the budget' }
