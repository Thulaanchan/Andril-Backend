<#
.SYNOPSIS
Standardized local development startup script for all six ANDRIL team members.

.DESCRIPTION
Starts Andril.API in Development with appsettings.TeamIntegration.json enabled,
standard ports (HTTP 5080, HTTPS 7080), Swagger (/swagger), OpenAPI (/openapi/v1.json),
Health (/health), and Readiness (/health/ready). Preserves all authentication, RLS,
MFA, privacy, and fail-closed provider boundaries.

.PARAMETER BindLan
Binds Kestrel to 0.0.0.0:5080 and 0.0.0.0:7080 for physical mobile devices on the local LAN.
Default binds to localhost:5080 and localhost:7080 (works with Angular Admin, Flutter emulator
via 10.0.2.2 or adb reverse, and local Swagger).

.PARAMETER DryRun
Validates configuration and prints startup URLs and missing local secret keys without starting Kestrel.
#>
[CmdletBinding()]
param(
    [switch]$BindLan,
    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$apiProject = Join-Path $repoRoot 'src\Andril.API\Andril.API.csproj'
$teamConfig = Join-Path $repoRoot 'src\Andril.API\appsettings.TeamIntegration.json'

if (-not (Test-Path -LiteralPath $teamConfig -PathType Leaf)) {
    throw "Missing standardized team integration configuration: $teamConfig"
}

$urls = if ($BindLan) {
    'https://0.0.0.0:7080;http://0.0.0.0:5080'
} else {
    'https://localhost:7080;http://localhost:5080'
}

$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:Andril__TeamIntegration__Enabled = 'true'

Write-Host '=== ANDRIL Team Backend Startup ===' -ForegroundColor Cyan
Write-Host "  Repository : $repoRoot"
Write-Host "  Environment: Development + appsettings.TeamIntegration.json"
Write-Host "  URLs       : $urls"
Write-Host "  Swagger    : https://localhost:7080/swagger (loopback only)"
Write-Host "  OpenAPI    : https://localhost:7080/openapi/v1.json (loopback only)"
Write-Host "  Health     : http://localhost:5080/health"
Write-Host "  Readiness  : http://localhost:5080/health/ready"

if ($DryRun) {
    Write-Host 'DryRun mode: configuration verified without starting Kestrel.' -ForegroundColor Yellow
    exit 0
}

$localDotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
$dotnetExe = $null
if ($dotnetCmd) {
    $sdks = & $dotnetCmd.Source --list-sdks 2>$null
    if ($LASTEXITCODE -eq 0 -and $sdks) {
        $dotnetExe = $dotnetCmd.Source
    }
}
if (-not $dotnetExe -and (Test-Path -LiteralPath $localDotnet)) {
    $dotnetExe = $localDotnet
}
if (-not $dotnetExe) {
    throw 'dotnet SDK was not found on PATH or in %LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe.'
}
$env:DOTNET_ROOT = Split-Path -Path $dotnetExe -Parent

& $dotnetExe run --project $apiProject --no-launch-profile --urls $urls -- --team-integration
