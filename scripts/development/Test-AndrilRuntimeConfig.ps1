<#
.SYNOPSIS
Validates presence, syntax, TLS VerifyFull, and restricted-role separation of ANDRIL runtime configuration
without printing secret values. Distinguishes MISSING, PLACEHOLDER, INVALID, OPTIONAL_FALLBACK, and VALID.
#>
[CmdletBinding()]
param(
    [string]$UserSecretsPath = (Join-Path $env:APPDATA 'Microsoft\UserSecrets\andril-backend-api-dev\secrets.json')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$configured = @{}
if (Test-Path -LiteralPath $UserSecretsPath -PathType Leaf) {
    $json = Get-Content -LiteralPath $UserSecretsPath -Raw | ConvertFrom-Json
    foreach ($prop in $json.PSObject.Properties) {
        if (-not [string]::IsNullOrWhiteSpace([string]$prop.Value)) {
            $configured[$prop.Name] = [string]$prop.Value
        }
    }
}

function Get-ConfigValue([string]$Key) {
    $envKey = $Key.Replace(':', '__')
    $envVal = [Environment]::GetEnvironmentVariable($envKey)
    if (-not [string]::IsNullOrWhiteSpace($envVal)) { return $envVal.Trim() }
    if ($configured.ContainsKey($Key)) { return $configured[$Key].Trim() }
    return $null
}

function Test-ConnString([string]$Value) {
    if ([string]::IsNullOrWhiteSpace($Value)) { return @{ Status = 'MISSING'; Parsed = $null } }
    if ($Value -match '^<.*>$' -or ($Value -notmatch '=' -and $Value -notmatch ';')) {
        return @{ Status = 'PLACEHOLDER'; Parsed = $null }
    }
    try {
        $csb = [System.Data.Common.DbConnectionStringBuilder]::new()
        $csb.set_ConnectionString($Value)
        $hostVal = if ($csb.ContainsKey('Host')) { [string]$csb['Host'] } elseif ($csb.ContainsKey('Server')) { [string]$csb['Server'] } else { '' }
        $dbVal = if ($csb.ContainsKey('Database')) { [string]$csb['Database'] } else { '' }
        $userVal = if ($csb.ContainsKey('Username')) { [string]$csb['Username'] } elseif ($csb.ContainsKey('User ID')) { [string]$csb['User ID'] } else { '' }
        if ([string]::IsNullOrWhiteSpace($hostVal) -or [string]::IsNullOrWhiteSpace($dbVal) -or [string]::IsNullOrWhiteSpace($userVal)) {
            return @{ Status = 'INVALID'; Parsed = $null }
        }
        $isLoopback = $hostVal -in @('localhost', '127.0.0.1', '::1')
        if (-not $isLoopback) {
            $ssl = if ($csb.ContainsKey('SSL Mode')) { [string]$csb['SSL Mode'] } elseif ($csb.ContainsKey('SslMode')) { [string]$csb['SslMode'] } else { '' }
            $rootCert = if ($csb.ContainsKey('Root Certificate')) { [string]$csb['Root Certificate'] } else { '' }
            if ($ssl -ine 'VerifyFull' -or [string]::IsNullOrWhiteSpace($rootCert) -or -not (Test-Path -LiteralPath $rootCert -PathType Leaf)) {
                return @{ Status = 'INVALID'; Parsed = $null }
            }
        }
        return @{ Status = 'VALID'; Parsed = @{ Host = $hostVal; Database = $dbVal; Username = $userVal } }
    } catch {
        return @{ Status = 'INVALID'; Parsed = $null }
    }
}

$accountsVal = Get-ConfigValue 'ConnectionStrings:AndrilAccounts'
$accountsCheck = Test-ConnString $accountsVal
$accountsNeedsIssuer = $accountsCheck.Parsed -and ($accountsCheck.Parsed.Username -match '^andril_accounts_runtime')

$mandatoryConnKeys = @(
    'ConnectionStrings:AndrilAccounts',
    'ConnectionStrings:AndrilMessagingRuntime',
    'ConnectionStrings:AndrilMessagingGrantIssuer',
    'ConnectionStrings:FinancialSessionAuthority',
    'ConnectionStrings:FinancialSessionAuthorityWriter',
    'ConnectionStrings:FinancialSessionRevisionReader',
    'ConnectionStrings:HobbiesGallery',
    'ConnectionStrings:HobbiesCommunity',
    'ConnectionStrings:HobbiesMap'
)
if ($accountsNeedsIssuer) {
    $mandatoryConnKeys += 'ConnectionStrings:AndrilAccountsGrantIssuer'
}

$mandatoryScalarKeys = @(
    'FinancialAuthority:ProviderSessionProjection',
    'FinancialAuthority:ProviderIssuer',
    'SupabaseAuth:ProjectUrl',
    'SupabaseAuth:SigningAlgorithm',
    'SupabaseAuth:Audience',
    'SupabaseIdentity:PublishableKey'
)

$nonValidCount = 0
$parsedConns = @{}
foreach ($key in $mandatoryConnKeys) {
    $res = Test-ConnString (Get-ConfigValue $key)
    if ($res.Parsed) { $parsedConns[$key] = $res.Parsed }
    if ($res.Status -ne 'VALID') { $nonValidCount++ }
    Write-Output "$key : $($res.Status)"
}

foreach ($key in $mandatoryScalarKeys) {
    $val = Get-ConfigValue $key
    $status = if ([string]::IsNullOrWhiteSpace($val)) { 'MISSING'; $nonValidCount++ }
        elseif ($val -match '^<.*>$') { 'PLACEHOLDER'; $nonValidCount++ }
        else { 'VALID' }
    Write-Output "$key : $status"
}

foreach ($optKey in @('ConnectionStrings:AndrilAccountsGrantIssuer', 'ConnectionStrings:DefaultConnection', 'ConnectionStrings:AndrilEconomy')) {
    if ($mandatoryConnKeys -contains $optKey) { continue }
    $val = Get-ConfigValue $optKey
    if ([string]::IsNullOrWhiteSpace($val)) {
        Write-Output "$optKey : OPTIONAL_FALLBACK"
    } else {
        $res = Test-ConnString $val
        Write-Output "$optKey : $($res.Status)"
    }
}

if ($parsedConns.ContainsKey('ConnectionStrings:FinancialSessionAuthorityWriter') -and
    $parsedConns.ContainsKey('ConnectionStrings:FinancialSessionRevisionReader') -and
    $parsedConns['ConnectionStrings:FinancialSessionAuthorityWriter'].Username -ceq $parsedConns['ConnectionStrings:FinancialSessionRevisionReader'].Username) {
    Write-Output 'RoleSeparation:FinancialSessionWriterVsReader : INVALID'
    $nonValidCount++
}

$totalMandatory = $mandatoryConnKeys.Count + $mandatoryScalarKeys.Count
Write-Output "Total non-valid mandatory keys: $nonValidCount / $totalMandatory"
