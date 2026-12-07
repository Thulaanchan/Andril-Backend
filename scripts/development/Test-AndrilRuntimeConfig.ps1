<#
.SYNOPSIS
Validates presence of required ANDRIL runtime configuration without printing secret values.
#>
[CmdletBinding()]
param(
    [string]$UserSecretsPath = (Join-Path $env:APPDATA 'Microsoft\UserSecrets\andril-backend-api-dev\secrets.json')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$requiredKeys = @(
    'ConnectionStrings:AndrilAccounts',
    'ConnectionStrings:AndrilAccountsGrantIssuer',
    'ConnectionStrings:DefaultConnection',
    'ConnectionStrings:AndrilEconomy',
    'ConnectionStrings:AndrilMessagingRuntime',
    'ConnectionStrings:AndrilMessagingGrantIssuer',
    'ConnectionStrings:FinancialSessionAuthority',
    'ConnectionStrings:FinancialSessionAuthorityWriter',
    'ConnectionStrings:FinancialSessionRevisionReader',
    'FinancialAuthority:ProviderSessionProjection',
    'FinancialAuthority:ProviderIssuer',
    'SupabaseAuth:ProjectUrl',
    'SupabaseAuth:SigningAlgorithm',
    'SupabaseAuth:Audience',
    'SupabaseIdentity:PublishableKey'
)

$configured = @{}
if (Test-Path -LiteralPath $UserSecretsPath -PathType Leaf) {
    $json = Get-Content -LiteralPath $UserSecretsPath -Raw | ConvertFrom-Json
    foreach ($prop in $json.PSObject.Properties) {
        if (-not [string]::IsNullOrWhiteSpace([string]$prop.Value)) {
            $configured[$prop.Name] = $true
        }
    }
}

$missingCount = 0
foreach ($key in $requiredKeys) {
    $envKey = $key.Replace(':', '__')
    $envVal = [Environment]::GetEnvironmentVariable($envKey)
    $isPresent = $configured.ContainsKey($key) -or (-not [string]::IsNullOrWhiteSpace($envVal))
    $status = if ($isPresent) { 'PRESENT' } else { 'MISSING'; $missingCount++ }
    Write-Output "$key : $status"
}
Write-Output "Total missing mandatory keys: $missingCount / $($requiredKeys.Count)"
