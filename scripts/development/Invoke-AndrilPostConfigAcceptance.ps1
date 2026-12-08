<#
.SYNOPSIS
Automated post-configuration acceptance sequence once runtime secrets are provisioned.
Starts TeamIntegration, verifies Swagger/OpenAPI parity and /health/ready, then stops Kestrel.
Never prints secret values.
#>
[CmdletBinding()]
param(
    [string]$BaseUrl = 'https://localhost:7080',
    [string]$LocalCaPemPath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'Register-AndrilPinnedLocalCa.ps1')
Enable-AndrilPinnedLocalCa -LocalCaPemPath $LocalCaPemPath

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$configCheck = Join-Path $PSScriptRoot 'Test-AndrilRuntimeConfig.ps1'
$configOutput = & powershell -NoProfile -ExecutionPolicy Bypass -File $configCheck
$configOutput | ForEach-Object { Write-Host $_ }
if (-not ($configOutput -match 'Total non-valid mandatory keys: 0 / \d+')) {
    throw 'Runtime configuration incomplete. Apply UserSecrets/Environment values before running acceptance.'
}

$startupScript = Join-Path $PSScriptRoot 'Start-AndrilTeamBackend.ps1'
$verifyScript = Join-Path $PSScriptRoot 'Test-AndrilBackendConnection.ps1'

$proc = Start-Process -FilePath 'powershell' -ArgumentList @(
    '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $startupScript
) -WorkingDirectory $repoRoot -PassThru -WindowStyle Hidden

try {
    $up = $false
    for ($i = 0; $i -lt 90; $i++) {
        try {
            $resp = Invoke-RestMethod -Uri "$BaseUrl/health" -TimeoutSec 2 -MaximumRedirection 0
            if ($resp.status -eq 'ok') { $up = $true; break }
        } catch {
            Start-Sleep -Seconds 1
        }
    }
    if (-not $up) { throw "Andril.API did not become reachable on $BaseUrl/health." }
    & powershell -NoProfile -ExecutionPolicy Bypass -File $verifyScript -BaseUrl $BaseUrl -LocalCaPemPath $LocalCaPemPath
} finally {
    if ($proc -and -not $proc.HasExited) {
        Stop-Process -Id $proc.Id -Force
    }
}
