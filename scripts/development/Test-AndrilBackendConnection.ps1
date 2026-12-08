<#
.SYNOPSIS
Verify a configured ANDRIL HTTPS backend without bypassing TLS validation.

.PARAMETER BaseUrl
The authorized HTTPS API origin. Defaults to the standardized local endpoint.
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

$origin = $null
if (-not [Uri]::TryCreate($BaseUrl, [UriKind]::Absolute, [ref]$origin) -or
    $origin.Scheme -ne 'https' -or [string]::IsNullOrWhiteSpace($origin.Host) -or
    $origin.UserInfo -or $origin.AbsolutePath -ne '/' -or
    $origin.Query -or $origin.Fragment) {
    throw 'BaseUrl must be an absolute HTTPS origin without credentials, path, query or fragment.'
}

$health = Invoke-RestMethod -Uri "$($origin.AbsoluteUri)health" -TimeoutSec 10 -MaximumRedirection 0
if ($health.status -ne 'ok') { throw 'Backend liveness did not report ok.' }

if ($origin.Host -eq 'localhost') {
    $swagger = Invoke-WebRequest -Uri "$($origin.AbsoluteUri)swagger/index.html" -TimeoutSec 10 -MaximumRedirection 0 -UseBasicParsing
    if ($swagger.StatusCode -ne 200) { throw 'Loopback Swagger did not return HTTP 200.' }
    $runtimeSwagger = Invoke-WebRequest -Uri "$($origin.AbsoluteUri)swagger/runtime/index.html" -TimeoutSec 10 -MaximumRedirection 0 -UseBasicParsing
    if ($runtimeSwagger.StatusCode -ne 200) { throw 'Runtime Swagger did not return HTTP 200.' }

    $inventoryPath = Join-Path $PSScriptRoot '../../contracts/openapi/api-inventory.v1.json'
    $inventory = Get-Content -LiteralPath $inventoryPath -Raw | ConvertFrom-Json
    $runtime = Invoke-RestMethod -Uri "$($origin.AbsoluteUri)openapi/v1.json" -TimeoutSec 30 -MaximumRedirection 0
    $actual = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $expected = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    function Normalize-Route([string]$route, [string]$method) {
        $route = $route -replace '\{([^}:]+):[^}]+\}', '{$1}'
        if ($route.Length -gt 1) { $route = $route.TrimEnd('/') }
        # The published photo path shares one placeholder for two distinct
        # UUID meanings. Only these two explicit aliases are equivalent.
        if (($method -ieq 'POST' -and $route -ceq '/api/v1/account/profiles/{module}/photos/{requestId}') -or
            ($method -ieq 'GET' -and $route -ceq '/api/v1/account/profiles/{module}/photos/{uploadId}')) {
            return '/api/v1/account/profiles/{module}/photos/{photoId}'
        }
        return $route
    }
    foreach ($path in $runtime.paths.PSObject.Properties) {
        foreach ($op in $path.Value.PSObject.Properties) {
            if ($op.Name -in @('get', 'post', 'put', 'patch', 'delete', 'head', 'options', 'trace')) {
                [void]$actual.Add("$($op.Name.ToUpperInvariant()) $(Normalize-Route $path.Name $op.Name)")
            }
        }
    }
    foreach ($entry in @($inventory.applicationHttpApis) + @($inventory.administrativeApis) + @($inventory.providerWebhooks) + @($inventory.healthReadinessApis)) {
        [void]$expected.Add("$($entry.method.ToUpperInvariant()) $(Normalize-Route $entry.route $entry.method)")
    }
    $missing = @($expected | Where-Object { -not $actual.Contains($_) } | Sort-Object)
    Write-Host "Runtime OpenAPI: $($actual.Count) registered operations; $($expected.Count - $missing.Count)/$($expected.Count) canonical operations present."
    if ($missing.Count -gt 0) {
        Write-Host 'Missing canonical operations:' -ForegroundColor Yellow
        $missing | ForEach-Object { Write-Host "  $_" }
        throw 'Incomplete runtime API inventory. Start TeamIntegration with approved configuration; the Swagger contract reference is not proof of runtime registration.'
    }
}

$readiness = Invoke-RestMethod -Uri "$($origin.AbsoluteUri)health/ready" -TimeoutSec 10 -MaximumRedirection 0
if ($readiness.status -ne 'ready') { throw 'Backend readiness did not report ready.' }

Write-Host "ANDRIL HTTPS connection verified: $($origin.GetLeftPart([UriPartial]::Authority))" -ForegroundColor Green
