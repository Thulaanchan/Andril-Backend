<#
.SYNOPSIS
Verify a configured ANDRIL HTTPS backend without bypassing TLS validation.

.PARAMETER BaseUrl
The authorized HTTPS API origin. Defaults to the standardized local endpoint.
#>
[CmdletBinding()]
param([string]$BaseUrl = 'https://localhost:7080')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$origin = $null
if (-not [Uri]::TryCreate($BaseUrl, [UriKind]::Absolute, [ref]$origin) -or
    $origin.Scheme -ne 'https' -or [string]::IsNullOrWhiteSpace($origin.Host) -or
    $origin.UserInfo -or $origin.AbsolutePath -ne '/' -or
    $origin.Query -or $origin.Fragment) {
    throw 'BaseUrl must be an absolute HTTPS origin without credentials, path, query or fragment.'
}

$health = Invoke-RestMethod -Uri "$($origin.AbsoluteUri)health" -TimeoutSec 10 -MaximumRedirection 0
if ($health.status -ne 'ok') { throw 'Backend liveness did not report ok.' }

$readiness = Invoke-RestMethod -Uri "$($origin.AbsoluteUri)health/ready" -TimeoutSec 10 -MaximumRedirection 0
if ($readiness.status -ne 'ready') { throw 'Backend readiness did not report ready.' }

if ($origin.Host -eq 'localhost') {
    $swagger = Invoke-WebRequest -Uri "$($origin.AbsoluteUri)swagger/index.html" -TimeoutSec 10 -MaximumRedirection 0 -UseBasicParsing
    if ($swagger.StatusCode -ne 200) { throw 'Loopback Swagger did not return HTTP 200.' }
}

Write-Host "ANDRIL HTTPS connection verified: $($origin.GetLeftPart([UriPartial]::Authority))" -ForegroundColor Green
