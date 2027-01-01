param(
    [Parameter(Mandatory = $true)]
    [string]$Label,
    [string]$OutDir = "tools/Benchmarks/Modularity/results",
    [switch]$IncludeTools
)

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..")).Path
$outPath = Join-Path $repoRoot $OutDir
New-Item -ItemType Directory -Force -Path $outPath | Out-Null
$reportFile = Join-Path $outPath "$Label.txt"

$projects = @(
    "tools/Benchmarks/Modularity/Bench.MinimalAot.cs",
    "tools/Benchmarks/Modularity/Bench.CoreMath.cs",
    "tools/Benchmarks/Modularity/Bench.PhysicsEmpty.cs",
    "tools/Benchmarks/Modularity/Bench.PhysicsRigidBodies.cs",
    "tools/Benchmarks/Modularity/Bench.PhysicsCharacters.cs",
    "tools/Benchmarks/Modularity/Bench.PhysicsVehiclesNoContacts.cs",
    "tools/Benchmarks/Modularity/Bench.PhysicsVehiclesWithContacts.cs",
    "tools/Benchmarks/Modularity/Bench.PhysicsFull.cs"
)

if ($IncludeTools) {
    $projects += @(
        "tools/Aot/Smoke.Audio.Aot.cs",
        "tools/Aot/Smoke.Networking.Aot.cs",
        "tools/Aot/Smoke.Physics.Aot.cs",
        "tools/Aot/Smoke.Platform.Aot.cs"
    )
}

$lines = [System.Collections.Generic.List[string]]::new()
$lines.Add("=== MODULARITY BENCHMARK: $Label ===")
$lines.Add("Date: $(Get-Date -Format 'o')")
$lines.Add("SDK: $(dotnet --version)")
$lines.Add("")

foreach ($proj in $projects) {
    $fullProj = Join-Path $repoRoot $proj
    $name = [System.IO.Path]::GetFileNameWithoutExtension($proj)
    $pubDir = Join-Path $outPath "publish\$Label\$name"
    Write-Host "Publishing $name..."
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $mapFlag = if ($name -like "Bench.Physics*" -or $name -eq "Bench.CoreMath") { "-p:IlcGenerateMapFile=true" } else { "" }
    $cmdArgs = @("publish", $fullProj, "-c", "Release", "-r", "win-x64", "--self-contained", "-p:TrimMode=full", "--nologo", "-o", $pubDir)
    if ($mapFlag) {
        $objDir = Join-Path $outPath "publish/$Label/maps/$name"
        $cmdArgs += @($mapFlag, "-p:NativeIntermediateOutputPath=$objDir/")
    }
    $pubOut = & dotnet @cmdArgs 2>&1
    $sw.Stop()
    if ($LASTEXITCODE -ne 0) {
        throw ($pubOut -join [Environment]::NewLine)
    }

    $exePath = Join-Path $pubDir "$name.exe"
    $exeSize = (Get-Item -LiteralPath $exePath).Length
    $files = Get-ChildItem -Path $pubDir -File -Recurse
    $pdbFiles = $files | Where-Object { $_.Extension -eq ".pdb" }
    $nonPdbFiles = $files | Where-Object { $_.Extension -ne ".pdb" }
    $pdbSize = ($pdbFiles | Measure-Object -Property Length -Sum).Sum
    if (-not $pdbSize) { $pdbSize = 0 }
    $distSize = ($nonPdbFiles | Measure-Object -Property Length -Sum).Sum
    if (-not $distSize) { $distSize = 0 }
    $fileCount = $nonPdbFiles.Count

    $runOut = & $exePath 2>&1
    if ($LASTEXITCODE) { throw "$name failed ($LASTEXITCODE): $runOut" }
    $runStatus = "ok ($($runOut | Select-Object -Last 1))"

    $lines.Add("AOT $name exeBytes=$exeSize distBytes=$distSize pdbBytes=$pdbSize files=$fileCount publishMs=$([math]::Round($sw.Elapsed.TotalMilliseconds, 1)) run=$runStatus")

    if ($mapFlag) {
        $mapFile = Get-Item -LiteralPath (Join-Path $objDir "$name.map.xml")
        $patterns = @("VehicleContactBuffer", "VehicleContactTracker", "CollectVehicleContacts", "FlushRagdollFlings", "RagdollFlingEvent", "VehicleController", "RagdollRig", "CharacterController", "GlbMeshImporter", "VulkanViewportRenderer")
        $hits = @()
        foreach ($pat in $patterns) {
            $found = Select-String -Path $mapFile.FullName -SimpleMatch -Pattern $pat -Quiet
            if ($found) { $hits += $pat }
        }
        $lines.Add("MAP $name hits=$($hits -join ',')")
    }
}

$lines.Add("")
Write-Host "Running Bench.RuntimeMetrics..."
$rtOut = & dotnet run -c Release --no-launch-profile --file (Join-Path $repoRoot "tools/Benchmarks/Modularity/Bench.RuntimeMetrics.cs") 2>&1
if ($LASTEXITCODE) { throw ($rtOut -join [Environment]::NewLine) }
foreach ($l in $rtOut) { $lines.Add("$l") }

$lines | Set-Content -Path $reportFile -Encoding UTF8
Write-Host "Saved report to $reportFile"
Get-Content $reportFile
