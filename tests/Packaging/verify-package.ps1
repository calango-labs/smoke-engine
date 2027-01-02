# Packs Smoke, Smoke.Testing and the command line, publishes a game that references only the engine package and checks which engine code
# remains. Then tests that game from a project that references the testing package
# and installs the command line from its package.
# Run on Windows x64 with the Native AOT toolchain. Pass -Run on a machine with a Vulkan GPU to start each game.
[CmdletBinding()]
param([switch]$Run)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$out = Join-Path $root 'work/package-check'
$feed = Join-Path $out 'feed'
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
New-Item -ItemType Directory -Force $feed | Out-Null
$globalPackages = (dotnet nuget locals global-packages --list) -replace '^[^:]*:\s*', ''
# The fallback folder below comes before the local feed, so a cached release of the same version would be tested in place of this build.
[xml]$properties = Get-Content -Raw (Join-Path $root 'Directory.Build.props')
$version = $properties.SelectSingleNode('//Version').InnerText
if (Get-ChildItem $globalPackages -Filter 'calango.smoke*' | Where-Object { Test-Path (Join-Path $_ $version) }) {
    $version = "$version-check.$([DateTime]::UtcNow.ToString('yyyyMMddHHmmss'))"
}
foreach ($project in 'Smoke', 'Smoke.Testing') {
    dotnet pack (Join-Path $root "src/$project") -c Release -p:SmokePack=true "-p:Version=$version" -o $feed --nologo -v quiet
    if ($LASTEXITCODE) { throw "Packing $project failed" }
}
dotnet pack (Join-Path $root 'src/Smoke.Cli') -c Release "-p:Version=$version" -o $feed --nologo -v quiet
if ($LASTEXITCODE) { throw 'Packing Smoke.Cli failed' }
$packages = @(Get-ChildItem $feed -Filter *.nupkg)
$testing = @($packages | Where-Object Name -Like 'Calango.Smoke.Testing.*')
if ($packages.Count -ne 3 -or $testing.Count -ne 1) { throw "Expected three packages but found $($packages.Name -join ', ')" }
foreach ($id in 'Calango.Smoke', 'Calango.Smoke.Testing', 'Calango.Smoke.Cli') {
    if ($packages.Name -notcontains "$id.$version.nupkg") { throw "$id does not have version $version" }
}

function Read-Package([string]$Id) {
    $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $feed "$Id.$version.nupkg"))
    try {
        $reader = [IO.StreamReader]::new($zip.GetEntry("$Id.nuspec").Open())
        try { [xml]$nuspec = $reader.ReadToEnd() } finally { $reader.Dispose() }
        @{ Assemblies = @($zip.Entries.Name -like '*.dll' | Sort-Object); Dependencies = @($nuspec.package.metadata.dependencies.group.dependency) }
    }
    finally { $zip.Dispose() }
}
$engine = Read-Package 'Calango.Smoke'
foreach ($assembly in 'Smoke.Testing.dll', 'Smoke.Inspection.dll', 'Smoke.Cli.dll', 'Smoke.Generators.dll', 'System.CommandLine.dll') {
    if ($engine.Assemblies -contains $assembly) { throw "The engine package carries $assembly" }
}
$contents = Read-Package 'Calango.Smoke.Testing'
if (($contents.Assemblies -join ',') -ne 'Smoke.Inspection.dll,Smoke.Testing.dll') { throw "The testing package carries $($contents.Assemblies -join ', ')" }
# Smoke.Testing uses engine internals, so it needs the engine from the same build.
$dependencies = @($contents.Dependencies | ForEach-Object { "$($_.id) $($_.version)" })
if (($dependencies -join ',') -ne "Calango.Smoke [$version]") { throw "The testing package depends on $($dependencies -join ', ')" }

@"
<configuration>
  <packageSources><clear /><add key="local" value="$feed" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="Calango.Smoke" /><package pattern="Calango.Smoke.Testing" /><package pattern="Calango.Smoke.Cli" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content (Join-Path $out 'NuGet.Config')

$removed = 'SmokeVolumetricFog', 'SmokeVolumetricClouds', 'SmokeLakeWater', 'SmokeGrass', 'SmokeGpuParticles'
$off = @($removed | ForEach-Object { "-p:$_=false" })
# effects-off calls every optional effect, so only the switches can remove it. physics proves that the symbol patterns match.
$variants = [ordered]@{ default = @(); minimal = $off; 'effects-off' = $off + '-p:UseEffects=true'; physics = @('-p:UsePhysics=true') }
$jobs = foreach ($name in $variants.Keys) {
    $dir = Join-Path $out $name
    Copy-Item -Recurse (Join-Path $PSScriptRoot 'Game') $dir -Exclude bin, obj
    # A private package folder keeps the local build of Smoke out of the user's NuGet cache.
    $arguments = @('publish', $dir, '-c', 'Release', '-r', 'win-x64', '-o', "$dir/publish", '--nologo',
        "-p:SmokeVersion=$version", "-p:RestorePackagesPath=$out/packages-$name", "-p:RestoreFallbackFolders=$globalPackages") + $variants[$name]
    Start-ThreadJob -Name $name { & dotnet @using:arguments 2>&1 | Out-String; if ($LASTEXITCODE) { throw "Publish failed" } }
}
$null = $jobs | Wait-Job
$results = [ordered]@{}
foreach ($job in $jobs) {
    $log = Receive-Job $job -ErrorAction Continue 2>&1 | Out-String
    if ($job.State -ne 'Completed') { throw "$($job.Name) publish failed`n$log" }
    if ($log -match '(?m): (warning|aviso) ') { throw "$($job.Name) published with warnings`n$log" }
    $dir = Join-Path $out $job.Name
    [xml]$map = Get-Content -Raw "$dir/obj/Release/net11.0/win-x64/native/PackageGame.map.xml"
    $nodes = @($map.ObjectNodes.ChildNodes | Where-Object { $_.Attributes['Name'] })
    $areas = [ordered]@{}
    foreach ($area in 'Smoke_Physics', 'BepuPhysics', 'BepuUtilities', 'Smoke_Navigation', 'DotRecast', 'Smoke_Audio', 'Smoke_Animation', 'Smoke_Networking',
        'Smoke_Assets', 'Smoke_GameFramework', 'Smoke_Graphics_Vulkan', 'VulkanVolumetricFogPass', 'VulkanVolumetricCloudPass', 'VulkanGrassFieldPass', 'VulkanGpuParticlePass') {
        # The assembly name starts a method symbol. Pass names can appear anywhere.
        $pattern = $area -like 'Vulkan*' ? $area : "^$area"
        $code = @($nodes | Where-Object { $_.LocalName -eq 'MethodCode' -and $_.Name -cmatch $pattern })
        $bytes = 0
        foreach ($method in $code) { $bytes += [long]$method.GetAttribute('Length') }
        $areas[$area] = [ordered]@{ methods = $code.Count; bytes = [long]$bytes }
    }
    $results[$job.Name] = [ordered]@{ executableBytes = (Get-Item "$dir/publish/PackageGame.exe").Length; code = $areas
        files = @(Get-ChildItem "$dir/publish" -Recurse -File | ForEach-Object Name) }
}
$jobs | Remove-Job
$results | ConvertTo-Json -Depth 5 | Tee-Object (Join-Path $out 'report.json')

if (-not $results.default.code.Smoke_Graphics_Vulkan.methods) { throw 'Missing renderer symbols. Check the map format before trusting this test.' }
if (-not $results.physics.code.Smoke_Physics.methods -or -not $results.physics.code.BepuPhysics.methods) { throw 'The physics control has no physics symbols' }
foreach ($name in 'default', 'minimal') {
    foreach ($area in 'Smoke_Physics', 'BepuPhysics', 'Smoke_Navigation', 'DotRecast', 'Smoke_Audio', 'Smoke_Animation', 'Smoke_Networking') {
        if ($results[$name].code[$area].methods) { throw "$name keeps unused $area code" }
    }
}
foreach ($pass in 'VulkanVolumetricFogPass', 'VulkanVolumetricCloudPass', 'VulkanGrassFieldPass', 'VulkanGpuParticlePass') {
    foreach ($name in 'minimal', 'effects-off') {
        if ($results[$name].code[$pass].methods) { throw "$name keeps $pass" }
    }
}
# Test the game the way a consumer does, with the testing package only in the test project.
$tests = Join-Path $out 'tests'
New-Item -ItemType Directory -Force $tests | Out-Null
foreach ($name in 'Game', 'Game.Tests') { Copy-Item -Recurse (Join-Path $PSScriptRoot $name) $tests -Exclude bin, obj }
dotnet test "$tests/Game.Tests" -c Release --nologo "-p:SmokeVersion=$version" "-p:RestorePackagesPath=$out/packages-tests" "-p:RestoreFallbackFolders=$globalPackages"
if ($LASTEXITCODE) { throw 'Testing the game with the packages failed' }
# Install the command line from its package and open each command group.
$env:NUGET_PACKAGES = "$out/packages-cli"
try { dotnet tool install Calango.Smoke.Cli --version $version --tool-path "$out/cli" --configfile (Join-Path $out 'NuGet.Config') }
finally { Remove-Item Env:NUGET_PACKAGES }
if ($LASTEXITCODE) { throw 'Installing the command line failed' }
foreach ($group in 'new', 'update', 'world', 'model', 'character', 'animation', 'capture', 'shader') {
    & "$out/cli/smoke.exe" $group --help | Out-Null
    if ($LASTEXITCODE) { throw "smoke $group --help failed" }
}
# Create a game with the command and use it the way its instructions say. NuGet.Config in the parent folder points to the local packages.
$starter = Join-Path $out 'Starter'
& "$out/cli/smoke.exe" new Starter --out $starter
if ($LASTEXITCODE) { throw 'smoke new failed' }
& "$out/cli/smoke.exe" new Starter --out $starter 2>$null
if ($LASTEXITCODE -ne 2) { throw 'smoke new did not refuse to overwrite a game' }
# A game stands alone. This keeps it from inheriting build files of the engine.
'<Project />' | Set-Content (Join-Path $starter 'Directory.Build.targets')
$starterPackages = @("-p:RestorePackagesPath=$out/packages-starter", "-p:RestoreFallbackFolders=$globalPackages", '-warnaserror', '--nologo')
dotnet test "$starter/Starter.slnx" -c Release @starterPackages
if ($LASTEXITCODE) { throw 'Testing the created game failed' }
dotnet publish "$starter/src/Starter" -c Release -o "$starter/publish" @starterPackages
if ($LASTEXITCODE) { throw 'Publishing the created game failed' }
if (Test-Path "$starter/publish/Smoke.dll") { throw 'The created game was not published with Native AOT' }
if ($results.minimal.executableBytes -ge $results.default.executableBytes) { throw 'Feature switches did not reduce the executable' }
if ($Run) {
    foreach ($name in $variants.Keys) {
        $process = Start-Process "$out/$name/publish/PackageGame.exe" -PassThru
        if (-not $process.WaitForExit(30000)) { $process.Kill(); throw "$name did not exit" }
        if ($process.ExitCode) { throw "$name exited with code $($process.ExitCode)" }
        Write-Output "$name rendered and exited"
    }
    # The created game has no reason to close by itself.
    $process = Start-Process "$starter/publish/Starter.exe" -PassThru
    if ($process.WaitForExit(5000)) { throw "The created game exited with code $($process.ExitCode)" }
    $null = $process.CloseMainWindow()
    if (-not $process.WaitForExit(10000)) { $process.Kill(); throw 'The created game did not close' }
    if ($process.ExitCode) { throw "The created game exited with code $($process.ExitCode)" }
    Write-Output 'The created game rendered and closed'
}
