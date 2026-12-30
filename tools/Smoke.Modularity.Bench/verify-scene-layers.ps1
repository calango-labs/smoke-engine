# Run on Windows x64 with the Native AOT toolchain from the engine checkout.
# Compares plain GameScene (baseline vs candidate) and layered GameScene + SceneLayerController
# using a single .csproj with compile-time probe selection (-p:Probe=ScenePlain|SceneLayers).
[CmdletBinding()]
param(
    [string]$BaselineRoot = 'work/reference',
    [long]$MaxPlainGrowthBytes = 4096
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$projectDir = Join-Path $PSScriptRoot 'Bench.OptionalGameplay'
$outRoot = Join-Path $repoRoot 'work/scene-layers-bench'
$reportPath = Join-Path $outRoot 'report.json'
New-Item -ItemType Directory -Force -Path $outRoot | Out-Null

function Inspect-NativeMap {
    param(
        [string]$MapPath,
        [string]$ProbeLabel
    )
    if (-not (Test-Path -LiteralPath $MapPath)) {
        throw "Native map not found for $ProbeLabel at $MapPath"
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

# 1. Publish and run ScenePlain against candidate source tree.
$plainCandOut = Join-Path $outRoot 'plain-candidate'
dotnet publish $projectDir -c Release -r win-x64 --self-contained -o $plainCandOut -p:Probe=ScenePlain
if ($LASTEXITCODE) { throw 'ScenePlain candidate publish failed' }
$plainCandExe = Join-Path $plainCandOut 'Bench.ScenePlain.exe'
$plainCandJson = (& $plainCandExe) | ConvertFrom-Json
if ($LASTEXITCODE) { throw 'ScenePlain candidate run failed' }
$plainCandBytes = (Get-Item -LiteralPath $plainCandExe).Length
$plainCandMap = Inspect-NativeMap -MapPath (Join-Path $projectDir 'obj/Release/net11.0/win-x64/native/Bench.ScenePlain.map.xml') -ProbeLabel 'ScenePlain (candidate)'

if ($plainCandMap.sceneLayerAllSymbolCount -ne 0) {
    throw "SceneLayer symbols survived trimming in ScenePlain candidate: $($plainCandMap.sceneLayerMethodNames -join ', ')"
}

# 2. Publish and run SceneLayers against candidate source tree.
$layersOut = Join-Path $outRoot 'layers-active'
dotnet publish $projectDir -c Release -r win-x64 --self-contained -o $layersOut -p:Probe=SceneLayers
if ($LASTEXITCODE) { throw 'SceneLayers publish failed' }
$layersExe = Join-Path $layersOut 'Bench.SceneLayers.exe'
$layersJson = (& $layersExe) | ConvertFrom-Json
if ($LASTEXITCODE) { throw 'SceneLayers run failed' }
$layersBytes = (Get-Item -LiteralPath $layersExe).Length
$layersMap = Inspect-NativeMap -MapPath (Join-Path $projectDir 'obj/Release/net11.0/win-x64/native/Bench.SceneLayers.map.xml') -ProbeLabel 'SceneLayers (active)'

if ($layersMap.sceneLayerAllSymbolCount -eq 0) {
    throw 'Expected positive SceneLayerController symbols in SceneLayers map, found none.'
}

# 3. Publish and run ScenePlain against baseline source tree (work/reference).
$plainBaseSection = $null
$plainGrowthBytes = $null
if ($BaselineRoot -and (Test-Path -LiteralPath $BaselineRoot)) {
    $refProjDir = Join-Path $outRoot 'plain-reference-project'
    $plainBaseOut = Join-Path $outRoot 'plain-baseline'
    $baseSrc = (Resolve-Path -LiteralPath (Join-Path $BaselineRoot 'src')).Path
    if (Test-Path -LiteralPath $refProjDir) { Remove-Item -Recurse -Force -LiteralPath $refProjDir }
    New-Item -ItemType Directory -Force -Path $refProjDir | Out-Null
    Copy-Item "$projectDir/ScenePlainProbe.cs", "$projectDir/Bench.OptionalGameplay.csproj" -Destination $refProjDir
    dotnet publish (Join-Path $refProjDir 'Bench.OptionalGameplay.csproj') -c Release -r win-x64 --self-contained -o $plainBaseOut -p:Probe=ScenePlain "-p:ProbeSource=$baseSrc"
    if ($LASTEXITCODE) { throw 'ScenePlain baseline publish failed' }
    $plainBaseExe = Join-Path $plainBaseOut 'Bench.ScenePlain.exe'
    $plainBaseJson = (& $plainBaseExe) | ConvertFrom-Json
    if ($LASTEXITCODE) { throw 'ScenePlain baseline run failed' }
    $plainBaseBytes = (Get-Item -LiteralPath $plainBaseExe).Length
    $plainBaseMap = Inspect-NativeMap -MapPath (Join-Path $refProjDir 'obj/Release/net11.0/win-x64/native/Bench.ScenePlain.map.xml') -ProbeLabel 'ScenePlain (baseline)'
    $plainGrowthBytes = $plainCandBytes - $plainBaseBytes

    $plainBaseSection = [ordered]@{
        baselineRoot = $BaselineRoot
        executableBytes = $plainBaseBytes
        map = $plainBaseMap
        metrics = $plainBaseJson
    }
}

$headSha = (git -C $repoRoot rev-parse HEAD).Trim()
$report = [ordered]@{
    schemaVersion = 1
    revision = $headSha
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
    plainBaseline = $plainBaseSection
    plainCandidate = [ordered]@{
        executableBytes = $plainCandBytes
        growthBytesVsBaseline = $plainGrowthBytes
        maxAllowedGrowthBytes = $MaxPlainGrowthBytes
        map = $plainCandMap
        metrics = $plainCandJson
    }
    layersActive = [ordered]@{
        executableBytes = $layersBytes
        deltaBytesVsPlainCandidate = $layersBytes - $plainCandBytes
        map = $layersMap
        metrics = $layersJson
    }
}

$report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $reportPath
Write-Output "Wrote report to $reportPath"
Write-Output "Plain baseline exe: $($plainBaseSection.executableBytes) B | Plain candidate exe: $plainCandBytes B | Growth: $plainGrowthBytes B"
Write-Output "Layers active exe: $layersBytes B | Delta vs plain: $($layersBytes - $plainCandBytes) B | SceneLayer methods: $($layersMap.sceneLayerMethodCount) ($($layersMap.sceneLayerMethodBytes) B), metadata nodes: $($layersMap.sceneLayerMetadataNodeCount)"

if ($null -ne $plainGrowthBytes -and $plainGrowthBytes -gt $MaxPlainGrowthBytes) {
    throw "Plain GameScene executable growth ($plainGrowthBytes B) exceeded budget ($MaxPlainGrowthBytes B)."
}
