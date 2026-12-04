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
Default binds to localhost:5080 and localhost:7080 (works with Angular Admin,
Flutter emulator HTTPS via adb reverse, and local Swagger).

.PARAMETER DryRun
Validates the team configuration and required .NET SDK, then prints startup URLs
without starting Kestrel. Runtime secrets and database readiness are checked by
/health/ready after startup.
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
$settings = Get-Content -LiteralPath $teamConfig -Raw | ConvertFrom-Json
if ($settings.Andril.TeamIntegration.Enabled -ne $true -or
    $settings.AccountSessions.Enabled -ne $true -or
    $settings.Learning.AiHistory.Enabled -ne $false -or
    $settings.Learning.AiRuntime.Enabled -ne $false) {
    throw 'Team integration configuration or Learning AI policy gate is invalid.'
}
$allowedOrigins = @($settings.Cors.AllowedOrigins)
if ($allowedOrigins.Count -ne 2 -or
    $allowedOrigins[0] -ne 'http://localhost:4200' -or
    $allowedOrigins[1] -ne 'https://localhost:4200') {
    throw 'Team CORS origins must remain restricted to localhost:4200.'
}

$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnetCmd) {
    throw 'A compatible .NET SDK must be installed and available on PATH.'
}
Push-Location $repoRoot
try {
    try {
        $sdkVersion = & $dotnetCmd.Source --version 2>$null
        if ($LASTEXITCODE -ne 0 -or -not $sdkVersion) {
            throw 'SDK resolution failed.'
        }
    }
    catch {
        throw 'The .NET SDK required by global.json is not available on PATH.'
    }
}
finally {
    Pop-Location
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
Write-Host "  .NET SDK   : $sdkVersion"
Write-Host "  Environment: Development + appsettings.TeamIntegration.json"
Write-Host "  URLs       : $urls"
Write-Host "  Swagger    : https://localhost:7080/swagger (loopback only)"
Write-Host "  OpenAPI    : https://localhost:7080/openapi/v1.json (loopback only)"
Write-Host "  Health     : https://localhost:7080/health"
Write-Host "  Readiness  : https://localhost:7080/health/ready"

if ($DryRun) {
    Write-Host 'DryRun mode: configuration verified without starting Kestrel.' -ForegroundColor Yellow
    exit 0
}

& $dotnetCmd.Source run --project $apiProject --no-launch-profile --urls $urls -- --team-integration
