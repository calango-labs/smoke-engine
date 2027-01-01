# Run on Windows x64 with the Native AOT toolchain from the engine checkout.
# Compares plain GameScene (baseline vs candidate) and layered GameScene + SceneLayerController
# using a single .csproj with compile-time probe selection (-p:Probe=ScenePlain|SceneLayers).
[CmdletBinding()]
param(
    [string]$BaselineRoot = 'work/reference',
    [switch]$AllowNoBaseline,
    [long]$MaxPlainGrowthBytes = 4096,
    [string]$RunId = ''
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../..')).Path
$projectDir = Join-Path $PSScriptRoot 'Bench.OptionalGameplay'
$benchRoot = Join-Path $repoRoot 'work/scene-layers-bench'
if ([string]::IsNullOrWhiteSpace($RunId)) {
    $RunId = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + ([guid]::NewGuid().ToString('N').Substring(0, 8))
}
$runRoot = Join-Path $benchRoot (Join-Path 'runs' $RunId)
$runReportPath = Join-Path $runRoot 'report.json'
$latestReportPath = Join-Path $benchRoot 'report.json'

function Get-GitTreeInfo {
    param([string]$RootPath)
    $resolved = (Resolve-Path -LiteralPath $RootPath).Path
    $isGit = $false
    $sha = $null
    $dirty = $null
    try {
        $topLevel = (& git -C $resolved rev-parse --show-toplevel 2>$null)
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($topLevel)) {
            $normTop = (Resolve-Path -LiteralPath $topLevel.Trim()).Path
            if ([string]::Equals($normTop, $resolved, [System.StringComparison]::OrdinalIgnoreCase)) {
                $isGit = $true
                $sha = (& git -C $resolved rev-parse HEAD 2>$null).Trim()
                $statusLines = @(& git -C $resolved status --porcelain 2>$null)
                $dirty = $statusLines.Count -gt 0
            }
        }
    }
    catch {
        $isGit = $false
    }

    return [ordered]@{
        path = $resolved
        isGitWorktree = $isGit
        revision = $sha
        dirty = $dirty
    }
}

# Validate baseline BEFORE publishing anything.
$useBaseline = $false
$resolvedBaselineRoot = $null
$baselineSrc = $null
$baselineExplicitlyProvided = $PSBoundParameters.ContainsKey('BaselineRoot')

if ($AllowNoBaseline -and -not $baselineExplicitlyProvided) {
    $useBaseline = $false
}
elseif ([string]::IsNullOrWhiteSpace($BaselineRoot)) {
    if ($AllowNoBaseline) {
        $useBaseline = $false
    }
    else {
        throw 'BaselineRoot is empty. Provide a valid -BaselineRoot or pass -AllowNoBaseline explicitly.'
    }
}
else {
    if (-not (Test-Path -LiteralPath $BaselineRoot -PathType Container)) {
        throw "Baseline root directory not found: '$BaselineRoot'. Pass a valid -BaselineRoot containing a 'src' directory, or omit -BaselineRoot with -AllowNoBaseline."
    }
    $resolvedBaselineRoot = (Resolve-Path -LiteralPath $BaselineRoot).Path
    $candidateBaseSrc = Join-Path $resolvedBaselineRoot 'src'
    if (-not (Test-Path -LiteralPath $candidateBaseSrc -PathType Container)) {
        throw "Baseline root '$resolvedBaselineRoot' does not contain required 'src' directory: '$candidateBaseSrc'."
    }
    $baselineSrc = (Resolve-Path -LiteralPath $candidateBaseSrc).Path
    $useBaseline = $true
}

New-Item -ItemType Directory -Force -Path $runRoot | Out-Null

function Inspect-NativeMap {
    param(
        [string]$MapPath,
        [string]$ProbeLabel,
        [datetime]$NotBeforeUtc
    )
    if (-not (Test-Path -LiteralPath $MapPath -PathType Leaf)) {
        throw "Native map not found for $ProbeLabel at $MapPath"
    }
    $mapItem = Get-Item -LiteralPath $MapPath
    if ($mapItem.LastWriteTimeUtc -lt $NotBeforeUtc.AddSeconds(-2)) {
        throw "Stale native map detected for $ProbeLabel at $MapPath (LastWriteTimeUtc=$($mapItem.LastWriteTimeUtc.ToString('o')), publishStartUtc=$($NotBeforeUtc.ToString('o')))."
    }

    [xml]$doc = Get-Content -LiteralPath $MapPath -Raw
    $nodes = $doc.ObjectNodes.ChildNodes
    $methods = @($nodes | Where-Object { $_.LocalName -eq 'MethodCode' })
    $hasInit = @($methods.Name -match 'Smoke_Hosting_GameScene__Initialize').Count -gt 0
    $hasDraw = @($methods.Name -match 'Smoke_Hosting_GameScene__Draw').Count -gt 0
    if (-not $hasInit -or -not $hasDraw) {
        throw "Missing GameScene control symbols in $ProbeLabel map (hasInit=$hasInit, hasDraw=$hasDraw). Check map format."
    }

    $layerMethods = @($methods | Where-Object { $_.Name -match 'Smoke_GameFramework_Smoke_Hosting_SceneLayer' })
    $layerAllNodes = @($nodes | Where-Object { $_.Name -match 'Smoke_GameFramework_Smoke_Hosting_SceneLayer' })
    $layerMethodBytes = if ($layerMethods.Count -gt 0) { ($layerMethods | Measure-Object -Property Length -Sum).Sum } else { 0 }
    $layerMetadataNodes = @($layerAllNodes | Where-Object { $_.LocalName -ne 'MethodCode' })

    return [ordered]@{
        mapPath = $MapPath
        lastWriteTimeUtc = $mapItem.LastWriteTimeUtc.ToString('o')
        methodCount = $methods.Count
        nativeMethodBytes = ($methods | Measure-Object -Property Length -Sum).Sum
        controlSymbolsPresent = [ordered]@{
            gameSceneInitialize = $hasInit
            gameSceneDraw = $hasDraw
        }
        sceneLayerMethodCount = $layerMethods.Count
        sceneLayerMethodBytes = $layerMethodBytes
        sceneLayerMetadataNodeCount = $layerMetadataNodes.Count
        sceneLayerMethodNames = @($layerMethods | ForEach-Object { $_.Name })
        sceneLayerAllSymbolCount = $layerAllNodes.Count
    }
}

function Publish-And-MeasureProbe {
    param(
        [string]$CsprojPath,
        [string]$ProbeName,
        [string]$AssemblyName,
        [string]$PublishOutDir,
        [string]$ProbeLabel,
        [string]$ProbeSourceOverride = ''
    )
    $csprojDir = Split-Path -Parent $CsprojPath
    $nativeDir = Join-Path $csprojDir 'obj/Release/net11.0/win-x64/native'
    $mapPath = Join-Path $nativeDir "$AssemblyName.map.xml"
    if (Test-Path -LiteralPath $nativeDir) {
        Get-ChildItem -LiteralPath $nativeDir -Filter "$AssemblyName.*" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    }

    $publishStartUtc = [datetime]::UtcNow
    $publishArgs = @(
        'publish', $CsprojPath,
        '-c', 'Release',
        '-r', 'win-x64',
        '--self-contained',
        '-o', $PublishOutDir,
        "-p:Probe=$ProbeName"
    )
    if (-not [string]::IsNullOrWhiteSpace($ProbeSourceOverride)) {
        $publishArgs += "-p:ProbeSource=$ProbeSourceOverride"
    }

    & dotnet @publishArgs | Out-Host
    if ($LASTEXITCODE) { throw "$ProbeLabel publish failed (exit=$LASTEXITCODE)" }

    $exePath = Join-Path $PublishOutDir "$AssemblyName.exe"
    $rawJson = & $exePath
    if ($LASTEXITCODE) { throw "$ProbeLabel execution failed (exit=$LASTEXITCODE)" }
    $metrics = $rawJson | ConvertFrom-Json
    $exeBytes = (Get-Item -LiteralPath $exePath).Length
    $mapInfo = Inspect-NativeMap -MapPath $mapPath -ProbeLabel $ProbeLabel -NotBeforeUtc $publishStartUtc

    $safeArchivedMap = Join-Path $runRoot (($ProbeLabel -replace '[^a-zA-Z0-9_-]', '_') + '.map.xml')
    Copy-Item -LiteralPath $mapPath -Destination $safeArchivedMap -Force
    $mapInfo.archivedMapPath = $safeArchivedMap

    return [ordered]@{
        executablePath = $exePath
        executableBytes = $exeBytes
        map = $mapInfo
        metrics = $metrics
    }
}

$candidateCsproj = Join-Path $projectDir 'Bench.OptionalGameplay.csproj'

# 1. Publish and run ScenePlain against candidate source tree.
$plainCand = Publish-And-MeasureProbe `
    -CsprojPath $candidateCsproj `
    -ProbeName 'ScenePlain' `
    -AssemblyName 'Bench.ScenePlain' `
    -PublishOutDir (Join-Path $runRoot 'plain-candidate') `
    -ProbeLabel 'ScenePlain-candidate'

if ($plainCand.map.sceneLayerAllSymbolCount -ne 0) {
    throw "SceneLayer symbols survived trimming in ScenePlain candidate: $($plainCand.map.sceneLayerMethodNames -join ', ')"
}

# 2. Publish and run SceneLayers against candidate source tree.
$layersActive = Publish-And-MeasureProbe `
    -CsprojPath $candidateCsproj `
    -ProbeName 'SceneLayers' `
    -AssemblyName 'Bench.SceneLayers' `
    -PublishOutDir (Join-Path $runRoot 'layers-active') `
    -ProbeLabel 'SceneLayers-active'

if ($layersActive.map.sceneLayerAllSymbolCount -eq 0) {
    throw 'Expected positive SceneLayerController symbols in SceneLayers map, found none.'
}

# 3. Publish and run ScenePlain against baseline source tree (when enabled).
$plainBaseSection = $null
$plainGrowthBytes = $null
$comparabilityDivergences = @()
$comparisonStatus = 'incomplete-no-baseline'
$baselineTreeInfo = $null

if ($useBaseline) {
    $baselineTreeInfo = Get-GitTreeInfo -RootPath $resolvedBaselineRoot
    $refProjDir = Join-Path $runRoot 'plain-reference-project'
    New-Item -ItemType Directory -Force -Path $refProjDir | Out-Null
    Copy-Item "$projectDir/ScenePlainProbe.cs", "$projectDir/Bench.OptionalGameplay.csproj" -Destination $refProjDir

    $plainBase = Publish-And-MeasureProbe `
        -CsprojPath (Join-Path $refProjDir 'Bench.OptionalGameplay.csproj') `
        -ProbeName 'ScenePlain' `
        -AssemblyName 'Bench.ScenePlain' `
        -PublishOutDir (Join-Path $runRoot 'plain-baseline') `
        -ProbeLabel 'ScenePlain-baseline' `
        -ProbeSourceOverride $baselineSrc

    $plainGrowthBytes = $plainCand.executableBytes - $plainBase.executableBytes

    # Verify workload comparability between plain baseline and plain candidate.
    $bm = $plainBase.metrics
    $cm = $plainCand.metrics
    if ($bm.batches -ne $cm.batches) {
        $comparabilityDivergences += "batches diverged: baseline=$($bm.batches), candidate=$($cm.batches)"
    }
    if ($bm.instances -ne $cm.instances) {
        $comparabilityDivergences += "instances diverged: baseline=$($bm.instances), candidate=$($cm.instances)"
    }
    if ($bm.firstSwapUpdates -ne $cm.firstSwapUpdates) {
        $comparabilityDivergences += "firstSwapUpdates diverged: baseline=$($bm.firstSwapUpdates), candidate=$($cm.firstSwapUpdates)"
    }
    foreach ($sc in @('noChange', 'swapAb', 'localAndMove')) {
        $bUpd = $bm.scenarios.$sc.updates
        $cUpd = $cm.scenarios.$sc.updates
        if ($bUpd -ne $cUpd) {
            $comparabilityDivergences += "scenario '$sc' updates diverged: baseline=$bUpd, candidate=$cUpd"
        }
    }

    $plainBaseSection = [ordered]@{
        baselineTree = $baselineTreeInfo
        executableBytes = $plainBase.executableBytes
        map = $plainBase.map
        metrics = $plainBase.metrics
    }

    if ($comparabilityDivergences.Count -gt 0) {
        $comparisonStatus = 'failed-comparability'
    }
    elseif ($plainGrowthBytes -gt $MaxPlainGrowthBytes) {
        $comparisonStatus = 'failed-budget'
    }
    else {
        $comparisonStatus = 'passed'
    }
}

$candidateTreeInfo = Get-GitTreeInfo -RootPath $repoRoot
$report = [ordered]@{
    schemaVersion = 2
    runId = $RunId
    timestampUtc = [datetime]::UtcNow.ToString('o')
    comparisonStatus = $comparisonStatus
    baselineEvaluated = $useBaseline
    candidateTree = $candidateTreeInfo
    sdk = (dotnet --version).Trim()
    rid = 'win-x64'
    configuration = 'Release'
    trimMode = 'full'
    units = [ordered]@{
        time = 'milliseconds'
        allocations = 'managed bytes allocated on measured thread (GC.GetAllocatedBytesForCurrentThread)'
        binarySize = 'bytes on disk'
    }
    instrumentationLimits = @(
        'GC.GetAllocatedBytesForCurrentThread measures managed allocations on the current thread only; it does not measure retained heap, native memory, or VRAM.',
        'Executable size on disk reflects AOT code, metadata, and alignment; it does not directly measure runtime RAM.',
        'Hidden resident instances remain in GameScene and GPU batch buffers; hiding a layer does not unload VRAM or eliminate per-instance visibility checks on CPU/GPU.'
    )
    comparabilityDivergences = $comparabilityDivergences
    plainBaseline = $plainBaseSection
    plainCandidate = [ordered]@{
        executableBytes = $plainCand.executableBytes
        growthBytesVsBaseline = $plainGrowthBytes
        maxAllowedGrowthBytes = $MaxPlainGrowthBytes
        map = $plainCand.map
        metrics = $plainCand.metrics
    }
    layersActive = [ordered]@{
        executableBytes = $layersActive.executableBytes
        deltaBytesVsPlainCandidate = $layersActive.executableBytes - $plainCand.executableBytes
        map = $layersActive.map
        metrics = $layersActive.metrics
    }
}

$jsonText = $report | ConvertTo-Json -Depth 12
Set-Content -LiteralPath $runReportPath -Value $jsonText
Set-Content -LiteralPath $latestReportPath -Value $jsonText
Write-Output "Wrote report to $runReportPath (and $latestReportPath)"

if ($useBaseline) {
    Write-Output "Comparison status: $comparisonStatus"
    Write-Output "Plain baseline exe: $($plainBaseSection.executableBytes) B | Plain candidate exe: $($plainCand.executableBytes) B | Growth: $plainGrowthBytes B (budget: $MaxPlainGrowthBytes B)"
}
else {
    Write-Output "Comparison status: $comparisonStatus (baseline skipped via -AllowNoBaseline; binary growth budget NOT verified)"
    Write-Output "Plain candidate exe: $($plainCand.executableBytes) B"
}
Write-Output "Layers active exe: $($layersActive.executableBytes) B | Delta vs plain: $($layersActive.executableBytes - $plainCand.executableBytes) B | SceneLayer methods: $($layersActive.map.sceneLayerMethodCount) ($($layersActive.map.sceneLayerMethodBytes) B), metadata nodes: $($layersActive.map.sceneLayerMetadataNodeCount)"

if ($comparabilityDivergences.Count -gt 0) {
    throw "ScenePlain baseline vs candidate comparability diverged: $($comparabilityDivergences -join '; ')"
}
if ($useBaseline -and $plainGrowthBytes -gt $MaxPlainGrowthBytes) {
    throw "Plain GameScene executable growth ($plainGrowthBytes B) exceeded budget ($MaxPlainGrowthBytes B)."
}
