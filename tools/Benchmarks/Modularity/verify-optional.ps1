# Run on Windows x64 with the Native AOT toolchain from the engine checkout.
[CmdletBinding()]
param(
    [long]$MaxExecutableBytes = 1900000,
    [string]$BaselineRoot,
    [long]$MaxGrowthBytes = 4096
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/gameplay-probe.ps1"
$out = Join-Path $PSScriptRoot '../../../work/optional-ci'
$report = Join-Path $out 'report.json'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$probe = Invoke-GameplayProbe -ProbeName EmptyHost -OutputDir $out
$metrics = $probe.Metrics
if ($metrics -notmatch 'allocatedBytes=0 ') { throw "Host check failed $metrics" }
$nodes = $probe.Nodes
$methods = @($nodes | Where-Object { $_.LocalName -eq 'MethodCode' })
if (-not ($methods.Name -match 'Smoke_Hosting_GameHost__Initialize') -or
    -not ($methods.Name -match 'Smoke_Hosting_GameHost__StepFrame')) {
    throw 'Missing host control symbol. Check the map format before trusting this test.'
}
# Allow only infrastructure required by the empty host. New modules are covered by default.
$allowed = @(
    'Hosting_GameContext', 'Hosting_GameEventBus', 'Hosting_GameEventBus_IEventChannel',
    'Hosting_GameHost', 'Hosting_GameHostBuilder', 'Hosting_GameServiceRegistry',
    'Hosting_GameServiceRegistry_ContributorSlot_1', 'Hosting_GameServiceRegistry_IContributorBucket',
    'Hosting_GameSubsystem', 'Hosting_IRenderSubsystem', 'Persistence_ISaveParticipant'
)
$pattern = 'Smoke_(?:GameFramework|Assets)_Smoke_(?!(?:' + ($allowed -join '|') + ')(?:__|$|[^a-zA-Z0-9_]|_(?:Int32|S_P_CoreLib|Smoke_)))'
$unexpected = @($nodes.Name -cmatch $pattern)
if ($metrics -notmatch 'startupBytes=(\d+) ') { throw 'Missing startup allocation measurement' }
$startup = [long]$Matches[1]
$byType = @{}
foreach ($method in $methods) {
    if ($method.Name -match '^(Smoke_.*?__)[^_].*') {
        $owner = $Matches[1].TrimEnd('_')
        $byType[$owner] += [long]$method.Length
    }
}
$bytes = $probe.ExecutableBytes
$result = [ordered]@{
    sdk = (dotnet --version)
    rid = 'win-x64'
    executableBytes = $bytes
    budgetBytes = $MaxExecutableBytes
    methodCount = $methods.Count
    nativeMethodBytes = ($methods | Measure-Object -Property Length -Sum).Sum
    largestEngineTypes = @($byType.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 20 Key, Value)
    startupBytes = $startup
    workload = $metrics
    unexpectedSymbols = $unexpected
}
if ($BaselineRoot) {
    $baseSrc = (Resolve-Path -LiteralPath (Join-Path $BaselineRoot 'src')).Path
    $base = Invoke-GameplayProbe -ProbeName EmptyHost -OutputDir (Join-Path $out 'reference') -SourceRoot $baseSrc
    $baseMetrics = $base.Metrics
    if ($baseMetrics -notmatch 'startupBytes=(\d+) ') { throw 'Reference measurement failed' }
    $result.referenceStartupBytes = [long]$Matches[1]
    $result.referenceExecutableBytes = $base.ExecutableBytes
    $result.growthBytes = $bytes - $result.referenceExecutableBytes
    $result.referenceWorkload = $baseMetrics
}
$result | ConvertTo-Json | Set-Content -LiteralPath $report
Get-Content -LiteralPath $report
if ($unexpected.Count) { throw 'Unused gameplay symbols survived trimming' }
if ($bytes -gt $MaxExecutableBytes) { throw 'Review the native size increase before changing the budget' }
if ($BaselineRoot) {
    if ($result.growthBytes -gt $MaxGrowthBytes) { throw 'Native executable growth exceeds the PR budget' }
    if ($startup -gt $result.referenceStartupBytes) { throw 'Empty host startup allocation increased' }
}
