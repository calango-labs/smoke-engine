# Administrative setup for the public engine. This script never changes visibility.
[CmdletBinding()]
param([switch]$Apply)
$ErrorActionPreference = 'Stop'
$repo = 'repos/calango-labs/smoke-engine'
$rulesFile = Join-Path $PSScriptRoot '../../.github/main-ruleset.json'
$policy = Get-Content $rulesFile -Raw | ConvertFrom-Json
# Verify the workflows during initial setup only. These checks do not gate PR merges.
$required = @(
    @{ context = 'Platform tests passed'; integration_id = 15368 }
    @{ context = 'Trimming, allocations and physics'; integration_id = 15368 }
    @{ context = 'Validate workflow definitions'; integration_id = 15368 }
)

function Invoke-EngineApi {
    param([string]$Endpoint, [string[]]$Options = @())
    $output = gh api --hostname github.com "$repo$Endpoint" @Options
    if ($LASTEXITCODE) { throw "GitHub request failed for $Endpoint" }
    if ($output) { $output | ConvertFrom-Json }
}

$repository = Invoke-EngineApi ''
if ($repository.full_name -ne 'calango-labs/smoke-engine' -or $repository.default_branch -ne 'main') {
    throw 'Unexpected repository or default branch.'
}
Write-Host "Repository $($repository.full_name) ($($repository.visibility))"
Write-Host "Setup checks $($required.context -join ', ')"
if (-not $Apply) { return }
if ($repository.visibility -ne 'public' -or -not $repository.permissions.admin) {
    throw 'Application requires the public engine and repository administrator permissions.'
}

$checks = (Invoke-EngineApi '/commits/main/check-runs?per_page=100').check_runs
foreach ($check in $required) {
    if (-not ($checks | Where-Object {
        $_.name -eq $check.context -and $_.app.id -eq $check.integration_id -and $_.conclusion -eq 'success'
    })) { throw "Missing successful main check $($check.context)" }
}

$existing = Invoke-EngineApi '/rulesets?includes_parents=false&per_page=100'
if (-not ($existing | Where-Object name -eq $policy.name)) {
    $null = Invoke-EngineApi '/rulesets' @('-X','POST','--input',$rulesFile)
} else {
    Write-Host 'Ruleset already exists. Review drift manually before changing it.'
}
$null = Invoke-EngineApi '/actions/permissions/fork-pr-contributor-approval' @(
    '-X','PUT','-f','approval_policy=all_external_contributors')
$null = Invoke-EngineApi '/private-vulnerability-reporting' @('-X','PUT')
$null = Invoke-EngineApi '' @('-X','PATCH','-f','security_and_analysis[secret_scanning][status]=enabled',
    '-f','security_and_analysis[secret_scanning_push_protection][status]=enabled')
$setup = Invoke-EngineApi '/code-scanning/default-setup'
if ($setup.state -ne 'configured') {
    $null = Invoke-EngineApi '/code-scanning/default-setup' @('-X','PATCH','-f','state=configured')
}
Write-Host 'Review the ruleset and security settings in GitHub. CodeQL setup runs asynchronously.'
