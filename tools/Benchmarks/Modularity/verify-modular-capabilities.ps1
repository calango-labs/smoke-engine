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
. "$PSScriptRoot/gameplay-probe.ps1"

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../..')).Path
$benchRoot = Join-Path $repoRoot 'work/modular-capabilities-bench'
if ([string]::IsNullOrWhiteSpace($RunId)) {
    $RunId = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + ([guid]::NewGuid().ToString('N').Substring(0, 8))
}
$runRoot = Join-Path $benchRoot (Join-Path 'runs' $RunId)
New-Item -ItemType Directory -Force -Path $runRoot | Out-Null

function Publish-And-Check {
    param(
        [string]$ProbeName,
        [string[]]$RequiredPatterns,
        [string[]]$ForbiddenPatterns
    )
    $probe = Invoke-GameplayProbe -ProbeName $ProbeName -OutputDir (Join-Path $runRoot $ProbeName)
    $nodes = $probe.Nodes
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
    Copy-Item -LiteralPath $probe.Map.FullName -Destination $archivedMap -Force

    return [ordered]@{
        probe = $ProbeName
        executableBytes = $probe.ExecutableBytes
        archivedMapPath = $archivedMap
        requiredSymbols = $requiredCounts
        forbiddenSymbols = $forbiddenCounts
        metrics = $probe.Metrics
    }
}

$residency = Publish-And-Check `
    -ProbeName 'ResidencyOnly' `
    -RequiredPatterns @('SceneResidencyController') `
    -ForbiddenPatterns @('ModularEquipmentAssembly', 'EquipmentUpgradeTracker', 'EncounterDirector', 'CinematicSequencer')

$equipment = Publish-And-Check `
    -ProbeName 'EquipmentOnly' `
    -RequiredPatterns @('ModularEquipmentAssembly', 'EquipmentUpgradeTracker') `
    -ForbiddenPatterns @('SceneResidencyController', 'StageCatalog', 'StageTransitionCoordinator', 'EncounterDirector', 'CinematicSequencer')

$integrated = Publish-And-Check `
    -ProbeName 'IntegratedLoop' `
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

Write-ProbeReport $report $runRoot $benchRoot
Write-Output "ResidencyOnly: $($residency.executableBytes) B | EquipmentOnly: $($equipment.executableBytes) B | IntegratedLoop: $($integrated.executableBytes) B"
