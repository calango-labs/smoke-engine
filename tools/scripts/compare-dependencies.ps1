# Report runtime dependencies that existing projects gained between two Release builds of the engine.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$BaselineRoot)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Get-SourceProject([string]$Root) {
    $projects = @{}
    foreach ($file in Get-ChildItem "$Root/src/*/*.csproj") {
        # Roslyn loads the generator at build time. It is not a runtime assembly.
        if ($file.BaseName -eq 'Smoke.Generators') { continue }
        $projects[$file.BaseName] = Join-Path $file.DirectoryName 'bin/Release/net11.0'
    }
    if (-not $projects.Count) { throw "Missing source projects in $Root" }
    $projects
}

function Get-Dependency([string]$Directory, [string]$Name) {
    $manifest = Get-Content -LiteralPath "$Directory/$Name.deps.json" -Raw | ConvertFrom-Json -AsHashtable
    $target = $manifest.targets[$manifest.runtimeTarget.name]
    $own = @($target.Keys | Where-Object { $_.Split('/')[0] -eq $Name })
    if ($own.Count -ne 1) { throw "Expected one entry for $Name in its manifest" }
    $entry = $target[$own[0]]
    # Ignore package version churn. NuGet audit evaluates version updates.
    @{
        Direct = @(if ($entry.ContainsKey('dependencies')) { $entry.dependencies.Keys })
        Reachable = @($target.Keys | Where-Object { $_ -ne $own[0] } | ForEach-Object { $_.Split('/')[0] })
    }
}

$previous = Get-SourceProject $BaselineRoot
$current = Get-SourceProject (Split-Path (Split-Path $PSScriptRoot))
$shared = @($previous.Keys | Where-Object { $current.ContainsKey($_) } | Sort-Object)
if (-not $shared.Count) { throw 'The two builds have no project in common' }
$failures = @(foreach ($name in $shared) {
    $before = Get-Dependency $previous[$name] $name
    $after = Get-Dependency $current[$name] $name
    $after.Direct | Where-Object { $_ -notin $before.Direct } | Sort-Object |
        ForEach-Object { "$name acquired direct dependency $_" }
    $after.Reachable | Where-Object { $_ -notin $before.Reachable -and $_ -notin $after.Direct } | Sort-Object |
        ForEach-Object { "$name acquired transitive dependency $_" }
})
if ($failures.Count) { throw ($failures -join "`n") }
"Compared dependency graphs of $($shared.Count) assemblies"
