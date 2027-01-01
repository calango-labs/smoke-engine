# Publishes and verifies static Native AOT compositions for modular gameplay capabilities:
# - ResidencyOnly (scenes/residency without equipment, encounters, or cinematics)
# - EquipmentOnly (modular equipment + upgrades without residency, stages, encounters, or cinematics)
# - IntegratedLoop (end-to-end 02-09 demonstration, Route A + Route B + 0-allocation steady-state benchmark)
[CmdletBinding()]
param(
    [string]$RunId = ''
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../..')).Path
$projectDir = Join-Path $PSScriptRoot 'Bench.OptionalGameplay'
$csprojPath = Join-Path $projectDir 'Bench.OptionalGameplay.csproj'
$benchRoot = Join-Path $repoRoot 'work/modular-capabilities-bench'
if ([string]::IsNullOrWhiteSpace($RunId)) {
    $RunId = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + ([guid]::NewGuid().ToString('N').Substring(0, 8))
}
$runRoot = Join-Path $benchRoot (Join-Path 'runs' $RunId)
New-Item -ItemType Directory -Force -Path $runRoot | Out-Null

function Publish-And-Check {
    param(
        [string]$ProbeName,
        [string]$AssemblyName,
        [string[]]$RequiredPatterns,
        [string[]]$ForbiddenPatterns
    )
    $nativeDir = Join-Path $projectDir 'obj/Release/net11.0/win-x64/native'
    $mapPath = Join-Path $nativeDir "$AssemblyName.map.xml"
    if (Test-Path -LiteralPath $nativeDir) {
        Get-ChildItem -LiteralPath $nativeDir -Filter "$AssemblyName.*" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    }

    $outDir = Join-Path $runRoot $ProbeName
    $startUtc = [datetime]::UtcNow
    & dotnet publish $csprojPath -c Release -r win-x64 --self-contained -p:TrimMode=full -o $outDir "-p:Probe=$ProbeName" | Out-Host
    if ($LASTEXITCODE) { throw "$ProbeName publish failed (exit=$LASTEXITCODE)" }

    $exePath = Join-Path $outDir "$AssemblyName.exe"
    $rawJson = & $exePath
    if ($LASTEXITCODE) { throw "$ProbeName execution failed (exit=$LASTEXITCODE)" }
    $metrics = $rawJson | ConvertFrom-Json
    $exeBytes = (Get-Item -LiteralPath $exePath).Length

    if (-not (Test-Path -LiteralPath $mapPath -PathType Leaf)) {
        throw "Map not found for $ProbeName at $mapPath"
    }
    $mapItem = Get-Item -LiteralPath $mapPath
    if ($mapItem.LastWriteTimeUtc -lt $startUtc.AddSeconds(-2)) {
        throw "Stale map detected for $ProbeName at $mapPath"
    }

    [xml]$doc = Get-Content -LiteralPath $mapPath -Raw
    $nodes = $doc.ObjectNodes.ChildNodes
    $nodeNames = @($nodes | ForEach-Object { $_.Name })

    $requiredCounts = [ordered]@{}
    foreach ($pat in $RequiredPatterns) {
        $matches = @($nodeNames -match $pat)
        $requiredCounts[$pat] = $matches.Count
        if ($matches.Count -eq 0) {
            throw "$ProbeName map missing required positive control symbol matching '$pat'."
        }
    }

    $forbiddenCounts = [ordered]@{}
    foreach ($pat in $ForbiddenPatterns) {
        $matches = @($nodeNames -match $pat)
        $forbiddenCounts[$pat] = $matches.Count
        if ($matches.Count -gt 0) {
            throw "$ProbeName map retained forbidden unused symbols matching '$pat': $($matches[0])"
        }
    }

    $archivedMap = Join-Path $runRoot "$ProbeName.map.xml"
    Copy-Item -LiteralPath $mapPath -Destination $archivedMap -Force

    return [ordered]@{
        probe = $ProbeName
        executableBytes = $exeBytes
        archivedMapPath = $archivedMap
        requiredSymbols = $requiredCounts
        forbiddenSymbols = $forbiddenCounts
        metrics = $metrics
    }
}

$residency = Publish-And-Check `
    -ProbeName 'ResidencyOnly' `
    -AssemblyName 'Bench.ResidencyOnly' `
    -RequiredPatterns @('SceneResidencyController') `
    -ForbiddenPatterns @('ModularEquipmentAssembly', 'EquipmentUpgradeTracker', 'EncounterDirector', 'CinematicSequencer')

$equipment = Publish-And-Check `
    -ProbeName 'EquipmentOnly' `
    -AssemblyName 'Bench.EquipmentOnly' `
    -RequiredPatterns @('ModularEquipmentAssembly', 'EquipmentUpgradeTracker') `
    -ForbiddenPatterns @('SceneResidencyController', 'StageCatalog', 'StageTransitionCoordinator', 'EncounterDirector', 'CinematicSequencer')

$integrated = Publish-And-Check `
    -ProbeName 'IntegratedLoop' `
    -AssemblyName 'Bench.IntegratedLoop' `
    -RequiredPatterns @('SceneResidencyController', 'StageTransitionCoordinator', 'CheckpointCoordinator', 'WorldSequenceRunner', 'ModularEquipmentAssembly', 'EquipmentUpgradeTracker', 'ImpactResolver', 'EncounterDirector', 'CinematicSequencer') `
    -ForbiddenPatterns @()

$report = [ordered]@{
    schemaVersion = 1
    runId = $RunId
    timestampUtc = [datetime]::UtcNow.ToString('o')
    sdk = (dotnet --version).Trim()
    rid = 'win-x64'
    configuration = 'Release'
    trimMode = 'full'
    residencyOnly = $residency
    equipmentOnly = $equipment
    integratedLoop = $integrated
}

$json = $report | ConvertTo-Json -Depth 12
$runReport = Join-Path $runRoot 'report.json'
$latestReport = Join-Path $benchRoot 'report.json'
Set-Content -LiteralPath $runReport -Value $json
Set-Content -LiteralPath $latestReport -Value $json
Write-Output "Wrote modular capabilities report to $runReport"
Write-Output "ResidencyOnly: $($residency.executableBytes) B | EquipmentOnly: $($equipment.executableBytes) B | IntegratedLoop: $($integrated.executableBytes) B"
