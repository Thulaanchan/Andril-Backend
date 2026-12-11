<#
.SYNOPSIS
Reproducible, secret-safe public client configuration and launch helper for all six ANDRIL team members.
Reads only public Supabase ProjectUrl (normalized to origin) and PublishableKey from local .NET UserSecrets
(never prints values), optionally encodes a public-only local dev CA PEM into ANDRIL_LOCAL_BACKEND_CA_PEM_B64,
writes gitignored Flutter/Angular local configs without UTF-8 BOM, and prints or runs device/browser launch commands.
#>
[CmdletBinding()]
param(
    [string]$DeviceId = '',
    [string]$ApiBaseUrl = 'https://localhost:7080',
    [string]$LocalCaPemPath = '',
    [string]$FrontendRepo = '',
    [string]$AdminRepo = '',
    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$backendRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$workspaceParent = Split-Path -Parent $backendRoot
if ([string]::IsNullOrWhiteSpace($FrontendRepo)) {
    $FrontendRepo = Join-Path $workspaceParent 'Andril-Frontend'
}
if ([string]::IsNullOrWhiteSpace($AdminRepo)) {
    $AdminRepo = Join-Path $workspaceParent 'Andril-Admin'
}

$secretsPath = Join-Path $env:APPDATA 'Microsoft\UserSecrets\andril-backend-api-dev\secrets.json'
if (-not (Test-Path -LiteralPath $secretsPath -PathType Leaf)) {
    throw "Missing local UserSecrets file at $secretsPath"
}
$json = Get-Content -LiteralPath $secretsPath -Raw | ConvertFrom-Json
$sbUri = [Uri]([string]$json.'SupabaseAuth:ProjectUrl').Trim()
$sbOrigin = $sbUri.GetLeftPart([UriPartial]::Authority)
$sbKey = ([string]$json.'SupabaseIdentity:PublishableKey').Trim()
if ($sbOrigin -notmatch '^https://[a-z0-9-]+\.supabase\.co$' -or [string]::IsNullOrWhiteSpace($sbKey)) {
    throw 'Invalid SupabaseAuth:ProjectUrl or missing SupabaseIdentity:PublishableKey in local UserSecrets.'
}

$caB64 = $null
if ([string]::IsNullOrWhiteSpace($LocalCaPemPath) -and $ApiBaseUrl -match '(?i)localhost|127\.0\.0\.1') {
    $defaultExport = Join-Path $env:LOCALAPPDATA 'Andril\dev-https-public.pem'
    if (-not (Test-Path -LiteralPath $defaultExport -PathType Leaf)) {
        $exportDir = Split-Path -Parent $defaultExport
        if (-not (Test-Path -LiteralPath $exportDir)) {
            New-Item -ItemType Directory -Force -Path $exportDir | Out-Null
        }
        dotnet dev-certs https --export-path $defaultExport --format PEM --no-password | Out-Null
        $pemText = Get-Content -LiteralPath $defaultExport -Raw
        if ($pemText -match 'PRIVATE KEY') {
            if ($pemText -match '(?s)(-----BEGIN CERTIFICATE-----.*?-----END CERTIFICATE-----)') {
                [System.IO.File]::WriteAllText($defaultExport, $Matches[1].Trim())
            }
        }
    }
    $LocalCaPemPath = $defaultExport
}
if (-not [string]::IsNullOrWhiteSpace($LocalCaPemPath)) {
    if (-not (Test-Path -LiteralPath $LocalCaPemPath -PathType Leaf)) {
        throw "Local public CA PEM file not found: $LocalCaPemPath"
    }
    $pemText = Get-Content -LiteralPath $LocalCaPemPath -Raw
    if ($pemText -match 'PRIVATE KEY') {
        throw 'Refusing to export private key material into public client configuration.'
    }
    $caB64 = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($LocalCaPemPath))
}

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$dartDefines = [ordered]@{
    ANDRIL_ENV                 = 'development'
    ANDRIL_SUPABASE_URL        = $sbOrigin
    ANDRIL_SUPABASE_PUBLIC_KEY = $sbKey
    ANDRIL_API_BASE_URL        = $ApiBaseUrl
    ANDRIL_AUTH_REDIRECT_URL   = 'andril://auth/callback'
}
$googleWebClientId = ([string]$json.'FlutterClient:GoogleServerClientId').Trim()
if (-not [string]::IsNullOrWhiteSpace($googleWebClientId)) {
    $dartDefines['ANDRIL_GOOGLE_SERVER_CLIENT_ID'] = $googleWebClientId
}
if ($caB64) {
    $dartDefines['ANDRIL_LOCAL_BACKEND_CA_PEM_B64'] = $caB64
}

$dartDefinesPath = Join-Path $FrontendRepo 'dart_defines.local.json'
$adminCfgPath = Join-Path $AdminRepo 'public\backend-config.json'

$adminCfg = [ordered]@{
    apiBaseUrl = $ApiBaseUrl
    adminAuth  = [ordered]@{
        projectUrl       = $sbOrigin
        publishableKey   = $sbKey
        enrollment       = 'pre-enrolled'
        landingPath      = '/dashboard'
        routePermissions = [ordered]@{
            dashboard                        = @{ permission = 'system.health.read' }
            'admin/system/health-monitoring' = @{ permission = 'system.health.read' }
            'admin/security/audit-logs'      = @{ permission = 'admin.audit.read' }
        }
    }
}

if (-not $DryRun) {
    if (Test-Path -LiteralPath $FrontendRepo -PathType Container) {
        [System.IO.File]::WriteAllText($dartDefinesPath, ($dartDefines | ConvertTo-Json), $utf8NoBom)
    }
    if (Test-Path -LiteralPath $AdminRepo -PathType Container) {
        [System.IO.File]::WriteAllText($adminCfgPath, ($adminCfg | ConvertTo-Json -Depth 5), $utf8NoBom)
    }
    if (-not [string]::IsNullOrWhiteSpace($DeviceId)) {
        adb -s $DeviceId reverse tcp:7080 tcp:7080
    }
}

Write-Output "Public client configs prepared (values redacted; DryRun=$($DryRun.IsPresent)): $dartDefinesPath, $adminCfgPath"
Write-Output 'Team launch commands:'
if (-not [string]::IsNullOrWhiteSpace($DeviceId)) {
    Write-Output "  adb -s $DeviceId reverse tcp:7080 tcp:7080"
    Write-Output "  cd `"$FrontendRepo`"; flutter run -d $DeviceId --dart-define-from-file=dart_defines.local.json"
} else {
    Write-Output "  adb reverse tcp:7080 tcp:7080"
    Write-Output "  cd `"$FrontendRepo`"; flutter run --dart-define-from-file=dart_defines.local.json"
}
Write-Output "  cd `"$AdminRepo`"; npm start"
