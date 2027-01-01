# Prepares an isolated workspace for an agent task and checks the result. See README.md.
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)][ValidateSet('prepare', 'check', 'self-test')][string]$Action,
    [string]$Task,
    [Parameter(Mandatory)][string]$Run,
    # The feed folder of an earlier run, to reuse its packages instead of packing the checkout again.
    [string]$Packages
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$engine = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$Run = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Run)

function Write-Json($value, $path) { $value | ConvertTo-Json -Depth 5 | Set-Content $path }

function Assert-NewRun([string]$run) {
    # Inside the repository an agent would find the engine source and inherit its build settings.
    $relative = [IO.Path]::GetRelativePath($engine, $run)
    if (-not $relative.StartsWith('..') -and -not [IO.Path]::IsPathRooted($relative)) { throw 'The run must be outside the engine repository' }
    if (Test-Path $run) { throw "'$run' already exists" }
}

function New-Packages([string]$feed) {
    $commit = git -C $engine rev-parse --short=12 HEAD
    if ($LASTEXITCODE) { throw 'Reading the engine commit failed' }
    $dirty = [bool](git -C $engine status --porcelain -- src Directory.Build.props Directory.Packages.props)
    # A version of its own keeps a cached or published Smoke package from being used instead.
    $version = "0.0.0-task.g$commit.$([DateTime]::UtcNow.ToString('yyyyMMddHHmmss'))"
    New-Item -ItemType Directory $feed | Out-Null
    foreach ($project in 'Smoke', 'Smoke.Testing') {
        $log = dotnet pack (Join-Path $engine "src/$project") -c Release -p:SmokePack=true "-p:Version=$version" -o $feed --nologo -v quiet 2>&1
        if ($LASTEXITCODE) { throw "Packing $project failed`n$($log | Out-String)" }
    }
    Write-Json ([ordered]@{ engineCommit = $commit; engineModified = $dirty; packageVersion = $version }) (Join-Path $feed 'packages.json')
}

function New-Workspace([string]$task, [string]$run, [string]$feed) {
    $source = Join-Path $PSScriptRoot "tasks/$task"
    $packages = Get-Content -Raw (Join-Path $feed 'packages.json') | ConvertFrom-Json
    $work = Join-Path $run 'work'
    New-Item -ItemType Directory $work | Out-Null

    Copy-Item (Join-Path $source 'start.cs') (Join-Path $work 'game.cs')
    Copy-Item (Join-Path $source 'prompt.md') (Join-Path $work 'TASK.md')
    Copy-Item (Join-Path $engine 'global.json') $work
    $cache = (dotnet nuget locals global-packages --list) -replace '^[^:]*:\s*', ''
    # RestorePackagesPath also wins over a NUGET_PACKAGES variable, which would send the packages to the shared cache.
    # Without FileBasedProgramCanSkipMSBuild=false, dotnet run can skip MSBuild and the build would not be counted.
    @"
<Project>
  <PropertyGroup>
    <SmokeVersion>$($packages.packageVersion)</SmokeVersion>
    <RestorePackagesPath>$run/packages</RestorePackagesPath>
    <RestoreFallbackFolders>$cache</RestoreFallbackFolders>
    <FileBasedProgramCanSkipMSBuild>false</FileBasedProgramCanSkipMSBuild>
    <ImportDirectoryPackagesProps>false</ImportDirectoryPackagesProps>
  </PropertyGroup>
</Project>
"@ | Set-Content (Join-Path $work 'Directory.Build.props')
    @'
<Project>
  <Target Name="RecordBuild" BeforeTargets="BeforeBuild" Condition="$(MSBuildProjectName.StartsWith('game'))">
    <WriteLinesToFile File="$(MSBuildThisFileDirectory)../builds.log" Lines="$([System.DateTime]::UtcNow.ToString('o'))" />
  </Target>
</Project>
'@ | Set-Content (Join-Path $work 'Directory.Build.targets')
    @"
<configuration>
  <packageSources><clear /><add key="local" value="$feed" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="Calango.Smoke" /><package pattern="Calango.Smoke.Testing" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content (Join-Path $work 'nuget.config')
    Write-Json ([ordered]@{
        schemaVersion = 1; task = $task; engineCommit = $packages.engineCommit; engineModified = $packages.engineModified
        packageVersion = $packages.packageVersion; preparedAt = [DateTime]::UtcNow.ToString('o'); checks = @()
    }) (Join-Path $run 'run.json')
}

function Test-Workspace([string]$run) {
    $file = Join-Path $run 'run.json'
    if (-not (Test-Path $file)) { throw "'$run' was not created by prepare" }
    $state = Get-Content -Raw $file | ConvertFrom-Json -AsHashtable -DateKind String
    $number = $state.checks.Count + 1
    $builds = Join-Path $run 'builds.log'
    $buildCount = (Test-Path $builds) ? @(Get-Content $builds).Count : 0

    # Check a copy, so the agent never sees the tests and its build count stays its own.
    $copy = Join-Path $run "check-$number/work"
    New-Item -ItemType Directory $copy | Out-Null
    Copy-Item (Join-Path $run 'work/*') $copy -Recurse -Force
    Get-ChildItem $copy -Recurse -Directory | Where-Object Name -In 'bin', 'obj' | Remove-Item -Recurse -Force
    Copy-Item (Join-Path $PSScriptRoot "tasks/$($state.task)/check.cs") $copy -Force

    $trx = Join-Path $run "check-$number/check.trx"
    $log = Join-Path $run "check-$number/check.log"
    $process = Start-Process dotnet -PassThru -NoNewWindow -WorkingDirectory $copy -RedirectStandardOutput $log -RedirectStandardError "$log.err" `
        -ArgumentList 'run', '--no-cache', '-c', 'Release', '--file', 'check.cs', '--', '-trx', "`"$trx`""
    $finished = $process.WaitForExit(300000)
    if (-not $finished) { $process.Kill($true); $process.WaitForExit() }

    $check = [ordered]@{ at = [DateTime]::UtcNow.ToString('o'); outcome = 'crashed'; agentBuilds = $buildCount; passed = 0; total = 0; failures = @() }
    $output = Get-Content $log, "$log.err"
    # Windows error 225. The result says nothing about the game, so it is not recorded.
    if ($output -match '0x800700E1') { throw "The antivirus blocked the test program. Log: $log" }
    if (-not $finished) { $check.outcome = 'timed-out' }
    elseif (Test-Path $trx) {
        [xml]$report = Get-Content -Raw $trx
        $counters = $report.TestRun.ResultSummary.Counters
        $check.passed = [int]$counters.passed
        $check.total = [int]$counters.total
        $check.failures = @($report.SelectNodes("//*[local-name()='UnitTestResult'][@outcome='Failed']") | ForEach-Object { $_.testName } | Sort-Object)
        $check.outcome = $process.ExitCode -eq 0 -and $check.total -gt 0 -and $check.passed -eq $check.total ? 'passed' : 'failed'
    }
    elseif ($errors = @($output | Select-String 'error [A-Z]+\d+' | ForEach-Object Line | Select-Object -Unique -First 5)) {
        $check.outcome = 'build-failed'
        $check.failures = $errors
    }
    $state.checks += $check
    Write-Json $state $file
    Write-Host "$($state.task) check $($number): $($check.outcome), $($check.passed) of $($check.total) tests, $buildCount agent builds. Log: $log"
    $check
}

try {
    $tasks = @(Get-ChildItem -Directory (Join-Path $PSScriptRoot 'tasks') | ForEach-Object Name)
    if ($Task -and $Task -notin $tasks) { throw "Unknown task '$Task'" }
    if ($Action -ne 'check') {
        if ($Action -eq 'prepare' -and -not $Task) { throw 'prepare needs -Task' }
        Assert-NewRun $Run
        if ($Packages) { $Packages = (Resolve-Path $Packages).Path }
        else {
            $Packages = Join-Path $Run 'feed'
            New-Packages $Packages
        }
    }
    switch ($Action) {
        'prepare' {
            New-Workspace $Task $Run $Packages
            Write-Host "Workspace ready: $(Join-Path $Run 'work')"
        }
        'check' { if ((Test-Workspace $Run).outcome -ne 'passed') { exit 1 } }
        'self-test' {
            if (-not $Task) {
                $failed = @($tasks | ForEach-Object -ThrottleLimit 3 -Parallel {
                    & $using:PSCommandPath self-test -Task $_ -Run (Join-Path $using:Run $_) -Packages $using:Packages
                    if ($LASTEXITCODE) { $_ }
                })
                if ($failed) { throw "Self-test failed: $($failed -join ', ')" }
                break
            }
            # A useful check rejects the starting point and accepts the reference solution.
            New-Workspace $Task $Run $Packages
            $source = Join-Path $PSScriptRoot "tasks/$Task"
            $start = Test-Workspace $Run
            if ($start.outcome -eq 'passed') { throw 'The check accepted the starting point' }
            # A start that already has a game must fail by its behavior, not because the tests do not compile.
            if ($start.outcome -ne 'failed' -and (Select-String -Quiet ':\s*Game\b' (Join-Path $source 'start.cs'))) { throw "The starting point did not run: $($start.outcome)" }
            Copy-Item -Force (Join-Path $source 'solution.cs') (Join-Path $Run 'work/game.cs')
            if ((Test-Workspace $Run).outcome -ne 'passed') { throw 'The check rejected the reference solution' }
            exit 0
        }
    }
}
catch {
    [Console]::Error.WriteLine($_)
    exit 2
}
