[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[a-z_][a-z0-9_]{0,62}\.natnqhjuxvjizgkaqlhp$')]
    [string] $ReadOnlyUsername,

    [Parameter(Mandatory)]
    [string] $Passfile,

    [switch] $InspectNow
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$psql = 'C:\Users\94752\OneDrive\Desktop\Andril-Database\PostgreSQL17\bin\psql.exe'
$ca = 'C:\Users\94752\OneDrive\Desktop\Andril migration documents\prod-ca-2021.crt'
$hostName = 'aws-1-ap-southeast-2.pooler.supabase.com'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$pass = (Resolve-Path -LiteralPath $Passfile -ErrorAction Stop).Path
if (-not (Test-Path -LiteralPath $psql -PathType Leaf) -or
    -not (Test-Path -LiteralPath $ca -PathType Leaf) -or
    $pass -match '(?i)[\\/](OneDrive|Dropbox|Google Drive)[\\/]' -or
    $pass.StartsWith($repo.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Missing PostgreSQL 17 client, CA, or protected passfile outside Git and synchronized folders.'
}
if ((& $psql --version) -notmatch '\b17\.\d+') { throw 'PostgreSQL 17 psql is required.' }
$passItem = Get-Item -LiteralPath $pass
if (($passItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw 'Protected passfile must not be a reparse point.'
}
$currentSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
$systemSid = [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::LocalSystemSid, $null)
$adminSid = [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)
foreach ($rule in (Get-Acl -LiteralPath $pass).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
    if ($rule.AccessControlType -eq 'Allow' -and
        ($rule.FileSystemRights -band [Security.AccessControl.FileSystemRights]::ReadData) -and
        $rule.IdentityReference -ne $currentSid -and
        $rule.IdentityReference -ne $systemSid -and
        $rule.IdentityReference -ne $adminSid) {
        throw 'Protected passfile ACL permits another principal to read it.'
    }
}
$databaseRole = $ReadOnlyUsername.Substring(0, $ReadOnlyUsername.IndexOf('.'))
if (-not $InspectNow) {
    Write-Host 'Read-only preflight passed. Add -InspectNow after reviewing the exact hosted endpoint and credential file.'
    return
}

$saved = @{}
foreach ($entry in Get-ChildItem Env: | Where-Object Name -Match '^PG') { $saved[$entry.Name] = $entry.Value }
try {
    foreach ($entry in Get-ChildItem Env: | Where-Object Name -Match '^PG') {
        Remove-Item -LiteralPath "Env:$($entry.Name)"
    }
    $env:PGSSLMODE = 'verify-full'
    $env:PGSSLROOTCERT = $ca
    $env:PGPASSFILE = $pass
    $env:PGOPTIONS = '-c default_transaction_read_only=on'
    $env:PGCONNECT_TIMEOUT = '15'
    foreach ($script in @('audit-migration-histories-readonly.psql', 'audit-messaging-release-readonly.sql')) {
        & $psql -X --no-password --set=ON_ERROR_STOP=1 --set="expected_role=$databaseRole" `
            --host $hostName --port 5432 --dbname postgres --username $ReadOnlyUsername `
            --file (Join-Path $PSScriptRoot $script)
        if ($LASTEXITCODE -ne 0) { throw "Hosted read-only inspection stopped during $script." }
    }
}
finally {
    foreach ($entry in Get-ChildItem Env: | Where-Object Name -Match '^PG') {
        Remove-Item -LiteralPath "Env:$($entry.Name)"
    }
    foreach ($name in $saved.Keys) { Set-Item -LiteralPath "Env:$name" -Value $saved[$name] }
}
