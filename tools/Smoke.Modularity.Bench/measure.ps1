param(
    [Parameter(Mandatory = $true)]
    [string]$Label,
    [string]$OutDir = "tools/Smoke.Modularity.Bench/results",
    [switch]$IncludeToolsAndSample
)

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$outPath = Join-Path $repoRoot $OutDir
New-Item -ItemType Directory -Force -Path $outPath | Out-Null
$reportFile = Join-Path $outPath "$Label.txt"

$projects = @(
    "tools/Smoke.Modularity.Bench/Bench.MinimalAot/Bench.MinimalAot.csproj",
    "tools/Smoke.Modularity.Bench/Bench.CoreMath/Bench.CoreMath.csproj",
    "tools/Smoke.Modularity.Bench/Bench.PhysicsEmpty/Bench.PhysicsEmpty.csproj",
    "tools/Smoke.Modularity.Bench/Bench.PhysicsRigidBodies/Bench.PhysicsRigidBodies.csproj",
    "tools/Smoke.Modularity.Bench/Bench.PhysicsCharacters/Bench.PhysicsCharacters.csproj",
    "tools/Smoke.Modularity.Bench/Bench.PhysicsVehiclesNoContacts/Bench.PhysicsVehiclesNoContacts.csproj",
    "tools/Smoke.Modularity.Bench/Bench.PhysicsVehiclesWithContacts/Bench.PhysicsVehiclesWithContacts.csproj",
    "tools/Smoke.Modularity.Bench/Bench.PhysicsFull/Bench.PhysicsFull.csproj"
)

if ($IncludeToolsAndSample) {
    $projects += @(
        "tools/Smoke.Audio.Aot/Smoke.Audio.Aot.csproj",
        "tools/Smoke.Physics.Aot/Smoke.Physics.Aot.csproj",
        "tools/Smoke.Platform.Aot/Smoke.Platform.Aot.csproj",
        "samples/BeaconRun/BeaconRun.csproj"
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
    $cmdArgs = @("publish", $fullProj, "-c", "Release", "-r", "win-x64", "--nologo", "-o", $pubDir)
    if ($mapFlag) { $cmdArgs += $mapFlag }
    $pubOut = & dotnet @cmdArgs 2>&1
    $sw.Stop()
    if ($LASTEXITCODE -ne 0) {
        $errLine = ($pubOut | Select-String -Pattern "error " | Select-Object -First 1)
        $lines.Add("AOT_FAIL $name exit=$LASTEXITCODE err=$errLine")
        continue
    }

    $exePath = Join-Path $pubDir "$name.exe"
    $exeSize = if (Test-Path $exePath) { (Get-Item $exePath).Length } else { 0 }
    $files = Get-ChildItem -Path $pubDir -File -Recurse
    $pdbFiles = $files | Where-Object { $_.Extension -eq ".pdb" }
    $nonPdbFiles = $files | Where-Object { $_.Extension -ne ".pdb" }
    $pdbSize = ($pdbFiles | Measure-Object -Property Length -Sum).Sum
    if (-not $pdbSize) { $pdbSize = 0 }
    $distSize = ($nonPdbFiles | Measure-Object -Property Length -Sum).Sum
    if (-not $distSize) { $distSize = 0 }
    $fileCount = $nonPdbFiles.Count
    $totalFiles = $files.Count

    $runStatus = "skipped"
    if ($name -ne "BeaconRun") {
        $runOut = & $exePath 2>&1
        $runStatus = if ($LASTEXITCODE -eq 0) { "ok ($($runOut | Select-Object -Last 1))" } else { "fail($LASTEXITCODE)" }
    }

    $lines.Add("AOT $name exeBytes=$exeSize distBytes=$distSize pdbBytes=$pdbSize files=$fileCount publishMs=$([math]::Round($sw.Elapsed.TotalMilliseconds, 1)) run=$runStatus")

    if ($mapFlag) {
        $objDir = Join-Path ([System.IO.Path]::GetDirectoryName($fullProj)) "obj\Release\net11.0\win-x64\native"
        $mapFile = Get-ChildItem -Path $objDir -Filter "*.map.xml" -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($mapFile) {
            $patterns = @("VehicleContactBuffer", "VehicleContactTracker", "CollectVehicleContacts", "FlushRagdollFlings", "RagdollFlingEvent", "VehicleController", "RagdollRig", "CharacterController", "GlbMeshImporter", "VulkanViewportRenderer")
            $hits = @()
            foreach ($pat in $patterns) {
                $found = Select-String -Path $mapFile.FullName -SimpleMatch -Pattern $pat -Quiet
                if ($found) { $hits += $pat }
            }
            $lines.Add("MAP $name hits=$($hits -join ',')")
        }
    }
}

$lines.Add("")
Write-Host "Running Bench.RuntimeMetrics..."
$rtOut = & dotnet run --project (Join-Path $repoRoot "tools/Smoke.Modularity.Bench/Bench.RuntimeMetrics/Bench.RuntimeMetrics.csproj") -c Release --no-launch-profile 2>&1
foreach ($l in $rtOut) { $lines.Add("$l") }

$lines | Set-Content -Path $reportFile -Encoding UTF8
Write-Host "Saved report to $reportFile"
Get-Content $reportFile
