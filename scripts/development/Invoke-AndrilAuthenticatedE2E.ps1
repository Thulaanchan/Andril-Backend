<#
.SYNOPSIS
Portable executable authenticated E2E acceptance runner for ANDRIL TeamIntegration runtime.
Covers module prerequisites, runtime Swagger parity, anonymous boundaries, ordinary-user flows across
Shared Core/Learning/Hobbies/Social/Communication, distinct-subject & foreign-resource isolation,
Admin permission gates (system.health.read allowed=true), and pre/post session revocation.
Tokens are read in-process via SecureString, environment variables, or interactive Read-Host -AsSecureString
and are never accepted as raw CLI strings, printed, or logged.
#>
[CmdletBinding()]
param(
    [string]$BaseUrl = 'https://localhost:7080',
    [string]$LocalCaPemPath = '',
    [SecureString]$OrdinaryToken,
    [SecureString]$ForeignToken,
    [SecureString]$AdminToken,
    [SecureString]$RevocableToken,
    [string]$ForeignConversationId = '00000000-0000-4000-8000-000000000001',
    [string]$ForeignReportId = '00000000-0000-4000-8000-000000000002',
    [string]$ForeignCvId = '00000000-0000-4000-8000-000000000003',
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

function ConvertFrom-AndrilSecureString {
    param([SecureString]$Secret)
    if ($null -eq $Secret -or $Secret.Length -eq 0) { return '' }
    $ptr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($Secret)
    try {
        return [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
    } finally {
        [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr)
    }
}

function Resolve-AndrilRoleToken {
    param(
        [string]$RoleName,
        [SecureString]$SecureParam,
        [string]$EnvVarName
    )
    $fromParam = ConvertFrom-AndrilSecureString -Secret $SecureParam
    if (-not [string]::IsNullOrWhiteSpace($fromParam)) { return $fromParam }
    $fromEnv = [Environment]::GetEnvironmentVariable($EnvVarName)
    if (-not [string]::IsNullOrWhiteSpace($fromEnv)) { return $fromEnv.Trim() }
    if ([Environment]::UserInteractive) {
        $entered = Read-Host -Prompt "Enter bearer token for role '$RoleName' (or set $EnvVarName)" -AsSecureString
        $resolved = ConvertFrom-AndrilSecureString -Secret $entered
        if (-not [string]::IsNullOrWhiteSpace($resolved)) { return $resolved }
    }
    throw "Missing runtime bearer token for role '$RoleName'. Supply via -$($RoleName)Token (SecureString), `$env:$EnvVarName, or interactive prompt."
}

function Test-AndrilModulePrerequisites {
    param([string]$TeamConfigPath, [Uri]$ApiOrigin)
    if (-not (Test-Path -LiteralPath $TeamConfigPath -PathType Leaf)) {
        throw "Missing TeamIntegration configuration: $TeamConfigPath"
    }
    $cfg = Get-Content -LiteralPath $TeamConfigPath -Raw | ConvertFrom-Json
    $checks = @(
        @{ Name = 'Andril.TeamIntegration.Enabled'; Value = $cfg.Andril.TeamIntegration.Enabled },
        @{ Name = 'AccountSessions.Enabled'; Value = $cfg.AccountSessions.Enabled },
        @{ Name = 'Admin.Runtime.Enabled'; Value = $cfg.Admin.Runtime.Enabled },
        @{ Name = 'Communication.Chat.Enabled'; Value = $cfg.Communication.Chat.Enabled },
        @{ Name = 'SharedGroups.EnablePersistence'; Value = $cfg.SharedGroups.EnablePersistence },
        @{ Name = 'SharedGroups.EnableLearning'; Value = $cfg.SharedGroups.EnableLearning },
        @{ Name = 'SharedGroups.EnableHobbies'; Value = $cfg.SharedGroups.EnableHobbies },
        @{ Name = 'SharedGroups.EnableSocial'; Value = $cfg.SharedGroups.EnableSocial },
        @{ Name = 'SocialMatching.EnablePersistence'; Value = $cfg.SocialMatching.EnablePersistence },
        @{ Name = 'SocialQuestionnaire.EnablePersistence'; Value = $cfg.SocialQuestionnaire.EnablePersistence }
    )
    foreach ($c in $checks) {
        if ($c.Value -ne $true) {
            throw "Module activation prerequisite '$($c.Name)' is not enabled in $TeamConfigPath"
        }
    }
    $readiness = Invoke-RestMethod -Uri "$($ApiOrigin.AbsoluteUri)health/ready" -TimeoutSec 10 -MaximumRedirection 0
    if ($readiness.status -ne 'ready' -or
        $readiness.checks.accountsDatabase.status -ne 'ready' -or
        $readiness.checks.supabaseAuth.status -ne 'configured' -or
        $readiness.checks.accountSessions.status -ne 'configured') {
        throw 'Backend /health/ready prerequisites (accountsDatabase, supabaseAuth, accountSessions) are not ready.'
    }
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
    @{ Id = 'E2E-HOB-02'; Category = 'Hobbies'; Method = 'GET'; Path = '/api/v1/groups/discover?module=hobbies&groupKind=2'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-HOB-03'; Category = 'Hobbies'; Method = 'GET'; Path = '/api/v1/hobbies/map/attractions'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-SOC-01'; Category = 'Social'; Method = 'GET'; Path = '/api/v1/social/questionnaires/active'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-SOC-02'; Category = 'Social'; Method = 'GET'; Path = '/api/v1/social/relationships/mutual-connections'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-COMM-01'; Category = 'Communication'; Method = 'GET'; Path = '/api/v1/communication/chat/conversations?module=social'; Role = 'Ordinary'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-FOR-01'; Category = 'ForeignIsolation'; Method = 'GET'; Path = '/api/v1/account/me'; Role = 'Foreign'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-FOR-02'; Category = 'ForeignIsolation'; Method = 'GET'; Path = "/api/v1/communication/chat/conversations/$ForeignConversationId/messages?module=social"; Role = 'Foreign'; ExpectedStatus = @(403, 404) },
    @{ Id = 'E2E-FOR-03'; Category = 'ForeignIsolation'; Method = 'GET'; Path = "/api/v1/social/safety/reports/$ForeignReportId"; Role = 'Foreign'; ExpectedStatus = @(403, 404) },
    @{ Id = 'E2E-FOR-04'; Category = 'ForeignIsolation'; Method = 'GET'; Path = "/api/learning/cvs/$ForeignCvId"; Role = 'Foreign'; ExpectedStatus = @(403, 404) },
    @{ Id = 'E2E-ADM-DENY-01'; Category = 'AdminDeny'; Method = 'GET'; Path = '/api/v1/admin/system/health'; Role = 'Ordinary'; ExpectedStatus = @(403) },
    @{ Id = 'E2E-ADM-DENY-02'; Category = 'AdminDeny'; Method = 'GET'; Path = '/api/v1/admin/access-control/audit'; Role = 'Ordinary'; ExpectedStatus = @(403) },
    @{ Id = 'E2E-ADM-01'; Category = 'Admin'; Method = 'GET'; Path = '/api/v1/admin/system/health'; Role = 'Admin'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-ADM-02'; Category = 'Admin'; Method = 'GET'; Path = '/api/v1/admin/access-control/audit'; Role = 'Admin'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-ADM-03'; Category = 'Admin'; Method = 'GET'; Path = '/api/v1/admin/access-control/me/permissions?permission=system.health.read'; Role = 'Admin'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-REV-00'; Category = 'SessionRevocation'; Method = 'GET'; Path = '/api/v1/account/me'; Role = 'Revocable'; ExpectedStatus = @(200) },
    @{ Id = 'E2E-REV-01'; Category = 'SessionRevocation'; Method = 'POST'; Path = '/api/v1/account/sessions/revoke'; Role = 'Revocable'; ExpectedStatus = @(200, 204) },
    @{ Id = 'E2E-REV-02'; Category = 'SessionRevocation'; Method = 'GET'; Path = '/api/v1/account/me'; Role = 'Revocable'; ExpectedStatus = @(401) }
)

$verifyScript = Join-Path $PSScriptRoot 'Test-AndrilBackendConnection.ps1'
$teamConfigPath = Join-Path $PSScriptRoot '..\..\src\Andril.API\appsettings.TeamIntegration.json'

if ($DryRun) {
    Write-Output "ANDRIL E2E Acceptance Plan: $($testPlan.Count) executable cases prepared for $($origin.AbsoluteUri)"
    foreach ($tc in $testPlan) {
        Write-Output ("  {0,-16} {1,-18} {2,-4} {3,-68} Role={4,-10} Expect={5}" -f $tc.Id, $tc.Category, $tc.Method, $tc.Path, $tc.Role, ($tc.ExpectedStatus -join '/'))
    }
    Write-Output "Swagger parity script: $verifyScript"
    return
}

& powershell -NoProfile -ExecutionPolicy Bypass -File $verifyScript -BaseUrl $BaseUrl -LocalCaPemPath $LocalCaPemPath
Test-AndrilModulePrerequisites -TeamConfigPath $teamConfigPath -ApiOrigin $origin

$tokens = @{
    Anonymous = ''
    Ordinary  = Resolve-AndrilRoleToken -RoleName 'Ordinary' -SecureParam $OrdinaryToken -EnvVarName 'ANDRIL_E2E_ORDINARY_TOKEN'
    Foreign   = Resolve-AndrilRoleToken -RoleName 'Foreign' -SecureParam $ForeignToken -EnvVarName 'ANDRIL_E2E_FOREIGN_TOKEN'
    Admin     = Resolve-AndrilRoleToken -RoleName 'Admin' -SecureParam $AdminToken -EnvVarName 'ANDRIL_E2E_ADMIN_TOKEN'
    Revocable = Resolve-AndrilRoleToken -RoleName 'Revocable' -SecureParam $RevocableToken -EnvVarName 'ANDRIL_E2E_REVOCABLE_TOKEN'
}

$ordinaryAccountId = $null
$foreignAccountId = $null
$passed = 0
$failed = 0

foreach ($tc in $testPlan) {
    $tok = $tokens[$tc.Role]
    $headers = @{}
    if (-not [string]::IsNullOrWhiteSpace($tok)) {
        $headers['Authorization'] = "Bearer $tok"
    }

    $reqPath = $tc.Path
    $body = $null
    $contentType = $null

    if ($tc.Id -eq 'E2E-REV-01') {
        $curResp = Invoke-RestMethod -Uri ($origin.AbsoluteUri.TrimEnd('/') + '/api/v1/account/sessions/current') -Method GET -Headers $headers -TimeoutSec 15 -MaximumRedirection 0
        if ($null -eq $curResp.revision) {
            throw 'Missing revision from /api/v1/account/sessions/current prior to revocation.'
        }
        $headers['Idempotency-Key'] = [guid]::NewGuid().ToString('D')
        $body = (@{ expectedRevision = [long]$curResp.revision; operation = 'revoke' } | ConvertTo-Json -Compress)
        $contentType = 'application/json'
    }

    $status = 0
    $rawContent = ''
    try {
        $reqParams = @{
            Uri                = ($origin.AbsoluteUri.TrimEnd('/') + $reqPath)
            Method             = $tc.Method
            Headers            = $headers
            TimeoutSec         = 15
            MaximumRedirection = 0
            UseBasicParsing    = $true
        }
        if ($null -ne $body) {
            $reqParams['Body'] = $body
            $reqParams['ContentType'] = $contentType
        }
        $resp = Invoke-WebRequest @reqParams
        $status = [int]$resp.StatusCode
        $rawContent = [string]$resp.Content
    } catch {
        if ($_.Exception.Response) {
            $status = [int]$_.Exception.Response.StatusCode
        } else {
            throw "Request failed for $($tc.Id) ($($tc.Method) $reqPath) without HTTP response."
        }
    }

    $casePassed = ($tc.ExpectedStatus -contains $status)
    $detail = "HTTP $status"

    if ($casePassed -and $tc.Id -eq 'E2E-CORE-01') {
        $me = $rawContent | ConvertFrom-Json
        $ordinaryAccountId = [string]$me.accountId
        if ([string]::IsNullOrWhiteSpace($ordinaryAccountId)) {
            $casePassed = $false; $detail = 'Missing accountId in Ordinary /account/me response'
        }
    } elseif ($casePassed -and $tc.Id -eq 'E2E-FOR-01') {
        $me = $rawContent | ConvertFrom-Json
        $foreignAccountId = [string]$me.accountId
        if ([string]::IsNullOrWhiteSpace($foreignAccountId) -or $foreignAccountId -eq $ordinaryAccountId) {
            $casePassed = $false; $detail = 'Foreign accountId must be non-empty and distinct from Ordinary accountId'
        } else {
            $detail = "HTTP $status (distinct subject verified)"
        }
    } elseif ($casePassed -and $tc.Id -eq 'E2E-ADM-03') {
        $perm = $rawContent | ConvertFrom-Json
        if ($perm.allowed -ne $true) {
            $casePassed = $false; $detail = "Expected allowed=true for system.health.read, got $($perm.allowed)"
        } else {
            $detail = "HTTP $status (allowed=true verified)"
        }
    }

    if ($casePassed) {
        $passed++
        Write-Host "$($tc.Id) [$($tc.Category)] PASS ($detail)" -ForegroundColor Green
    } else {
        $failed++
        Write-Host "$($tc.Id) [$($tc.Category)] FAIL ($detail, expected $($tc.ExpectedStatus -join '/'))" -ForegroundColor Red
    }
}

Write-Output "E2E Summary: $passed passed, $failed failed / $($testPlan.Count) total"
if ($failed -gt 0) { throw "$failed E2E acceptance test case(s) failed." }
