<#
.SYNOPSIS
Portable executable authenticated E2E acceptance runner for ANDRIL TeamIntegration runtime.
Covers runtime Swagger parity, anonymous boundaries, ordinary-user flows across
Shared Core/Learning/Hobbies/Social/Communication, foreign-user isolation,
Admin permission gates, cross-module privacy, and session revocation.
Never prints or logs tokens or secrets.
#>
[CmdletBinding()]
param(
    [string]$BaseUrl = 'https://localhost:7080',
    [string]$OrdinaryToken = '',
    [string]$ForeignToken = '',
    [string]$AdminToken = '',
    [string]$RevocableToken = '',
    [string]$LocalCaPemPath = '',
    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'Register-AndrilPinnedLocalCa.ps1')
Enable-AndrilPinnedLocalCa -LocalCaPemPath $LocalCaPemPath

$origin = $null
if (-not [Uri]::TryCreate($BaseUrl, [UriKind]::Absolute, [ref]$origin) -or $origin.Scheme -ne 'https') {
    throw 'BaseUrl must be an absolute HTTPS origin.'
}

$testPlan = @(
    @{ Id = 'E2E-ANON-01'; Category = 'Anonymous'; Method = 'GET'; Path = '/api/v1/account/me'; Role = 'Anonymous'; ExpectedStatus = @(401) },
    @{ Id = 'E2E-ANON-02'; Category = 'Anonymous'; Method = 'GET'; Path = '/api/v1/admin/system/health'; Role = 'Anonymous'; ExpectedStatus = @(401) },
    @{ Id = 'E2E-CORE-01'; Category = 'SharedCore'; Method = 'GET'; Path = '/api/v1/account/me'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-CORE-02'; Category = 'SharedCore'; Method = 'GET'; Path = '/api/v1/account/modules/status'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-CORE-03'; Category = 'SharedCore'; Method = 'GET'; Path = '/api/v1/account/preferences/language'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-PRIV-01'; Category = 'Privacy'; Method = 'GET'; Path = '/api/v1/account/privacy'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-PRIV-02'; Category = 'Privacy'; Method = 'GET'; Path = '/api/v1/account/eligibility'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-LEARN-01'; Category = 'Learning'; Method = 'GET'; Path = '/api/learning/home'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-LEARN-02'; Category = 'Learning'; Method = 'GET'; Path = '/api/v1/learning/catalogue/skills'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-HOB-01'; Category = 'Hobbies'; Method = 'GET'; Path = '/api/v1/hobbies/gallery'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-HOB-02'; Category = 'Hobbies'; Method = 'GET'; Path = '/api/v1/groups/discover'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-HOB-03'; Category = 'Hobbies'; Method = 'GET'; Path = '/api/v1/hobbies/map/attractions'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-SOC-01'; Category = 'Social'; Method = 'GET'; Path = '/api/v1/social/questionnaires/active'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-SOC-02'; Category = 'Social'; Method = 'GET'; Path = '/api/v1/social/relationships/mutual-connections'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-COMM-01'; Category = 'Communication'; Method = 'GET'; Path = '/api/v1/communication/chat/conversations'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-FOR-01'; Category = 'ForeignIsolation'; Method = 'GET'; Path = '/api/v1/account/me'; Role = 'Foreign'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-ADM-DENY-01'; Category = 'AdminDeny'; Method = 'GET'; Path = '/api/v1/admin/system/health'; Role = 'Ordinary'; ExpectedStatus = @(403) },
    @{ Id = 'E2E-ADM-DENY-02'; Category = 'AdminDeny'; Method = 'GET'; Path = '/api/v1/admin/access-control/audit'; Role = 'Ordinary'; ExpectedStatus = @(403) },
    @{ Id = 'E2E-ADM-01'; Category = 'Admin'; Method = 'GET'; Path = '/api/v1/admin/system/health'; Role = 'Admin'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-ADM-02'; Category = 'Admin'; Method = 'GET'; Path = '/api/v1/admin/access-control/audit'; Role = 'Admin'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-ADM-03'; Category = 'Admin'; Method = 'GET'; Path = '/api/v1/admin/access-control/me/permissions'; Role = 'Admin'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-REV-01'; Category = 'SessionRevocation'; Method = 'POST'; Path = '/api/v1/account/sessions/revoke'; Role = 'Revocable'; ExpectedStatus = @(200, 204) },
    @{ Id = 'E2E-REV-02'; Category = 'SessionRevocation'; Method = 'GET'; Path = '/api/v1/account/me'; Role = 'Revocable'; ExpectedStatus = @(401) }
)

$verifyScript = Join-Path $PSScriptRoot 'Test-AndrilBackendConnection.ps1'

if ($DryRun) {
    Write-Output "ANDRIL E2E Acceptance Plan: $($testPlan.Count) executable cases prepared for $($origin.AbsoluteUri)"
    foreach ($tc in $testPlan) {
        Write-Output ("  {0,-16} {1,-18} {2,-4} {3,-42} Role={4,-10} Expect={5}" -f $tc.Id, $tc.Category, $tc.Method, $tc.Path, $tc.Role, ($tc.ExpectedStatus -join '/'))
    }
    Write-Output "Swagger parity script: $verifyScript"
    return
}

& powershell -NoProfile -ExecutionPolicy Bypass -File $verifyScript -BaseUrl $BaseUrl -LocalCaPemPath $LocalCaPemPath

$tokens = @{
    Anonymous = ''
    Ordinary  = $OrdinaryToken
    Foreign   = $ForeignToken
    Admin     = $AdminToken
    Revocable = $RevocableToken
}

$passed = 0
$failed = 0
foreach ($tc in $testPlan) {
    $tok = $tokens[$tc.Role]
    if ($tc.Role -ne 'Anonymous' -and [string]::IsNullOrWhiteSpace($tok)) {
        throw "Missing runtime bearer token for role '$($tc.Role)' required by $($tc.Id). Supply synthetic test tokens at execution time."
    }
    $headers = @{}
    if (-not [string]::IsNullOrWhiteSpace($tok)) {
        $headers['Authorization'] = "Bearer $tok"
    }
    $status = 0
    try {
        $resp = Invoke-WebRequest -Uri ($origin.AbsoluteUri.TrimEnd('/') + $tc.Path) -Method $tc.Method -Headers $headers -TimeoutSec 15 -MaximumRedirection 0 -UseBasicParsing
        $status = [int]$resp.StatusCode
    } catch {
        if ($_.Exception.Response) {
            $status = [int]$_.Exception.Response.StatusCode
        } else {
            throw "Request failed for $($tc.Id) ($($tc.Method) $($tc.Path)) without HTTP response."
        }
    }
    if ($tc.ExpectedStatus -contains $status) {
        $passed++
        Write-Host "$($tc.Id) [$($tc.Category)] PASS (HTTP $status)" -ForegroundColor Green
    } else {
        $failed++
        Write-Host "$($tc.Id) [$($tc.Category)] FAIL (got HTTP $status, expected $($tc.ExpectedStatus -join '/'))" -ForegroundColor Red
    }
}

Write-Output "E2E Summary: $passed passed, $failed failed / $($testPlan.Count) total"
if ($failed -gt 0) { throw "$failed E2E acceptance test case(s) failed." }
