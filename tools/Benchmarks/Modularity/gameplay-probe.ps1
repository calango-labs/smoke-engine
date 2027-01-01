# Only the probe and its engine references vary between Native AOT comparisons.
function Invoke-GameplayProbe {
    param(
        [Parameter(Mandatory)][ValidateSet('EmptyHost','ScenePlain','SceneLayers','ResidencyOnly','EquipmentOnly','IntegratedLoop')]
        [string]$ProbeName,
        [Parameter(Mandatory)][string]$OutputDir,
        [string]$SourceRoot
    )
    $project = Join-Path $PSScriptRoot 'Bench.OptionalGameplay'
    $assembly = if ($ProbeName -eq 'EmptyHost') { 'Bench.OptionalGameplay' } else { "Bench.$ProbeName" }
    $options = @("-p:Probe=$ProbeName")
    if ($SourceRoot) {
        # Compile the candidate workload against the baseline in a separate restore directory.
        $reference = "$OutputDir-project"
        New-Item -ItemType Directory -Force -Path $reference | Out-Null
        Copy-Item "$project/${ProbeName}Probe.cs", "$project/Bench.OptionalGameplay.csproj" -Destination $reference
        $project = $reference
        $options += "-p:ProbeSource=$SourceRoot"
    }

    # Force ILC to emit a fresh map even on repeated local runs.
    $native = Join-Path $project 'obj/Release/net11.0/win-x64/native'
    if (Test-Path -LiteralPath $native) {
        Get-ChildItem -LiteralPath $native -File -Filter "$assembly.*" | Remove-Item -Force
    }
    $start = [datetime]::UtcNow
    dotnet publish $project -c Release -r win-x64 --self-contained -o $OutputDir @options | Out-Host
    if ($LASTEXITCODE) { throw "$ProbeName publish failed (exit=$LASTEXITCODE)" }

    $map = Get-Item -LiteralPath (Join-Path $native "$assembly.map.xml")
    if ($map.LastWriteTimeUtc -lt $start.AddSeconds(-2)) { throw "Stale map for $ProbeName at $map" }
    $exe = Get-Item -LiteralPath (Join-Path $OutputDir "$assembly.exe")
    $output = & $exe.FullName
    if ($LASTEXITCODE) { throw "$ProbeName execution failed (exit=$LASTEXITCODE)" }
    [xml]$document = Get-Content -LiteralPath $map.FullName -Raw
    [pscustomobject]@{
        ExecutableBytes = $exe.Length
        Map = $map
        Nodes = $document.ObjectNodes.ChildNodes
        Metrics = if ($ProbeName -eq 'EmptyHost') { $output } else { $output | ConvertFrom-Json }
    }
}

function Write-ProbeReport($Report, $RunRoot, $BenchRoot) {
    $json = $Report | ConvertTo-Json -Depth 12
    $path = Join-Path $RunRoot 'report.json'
    Set-Content -LiteralPath $path -Value $json
    Set-Content -LiteralPath (Join-Path $BenchRoot 'report.json') -Value $json
    Write-Output "Wrote report to $path"
}
