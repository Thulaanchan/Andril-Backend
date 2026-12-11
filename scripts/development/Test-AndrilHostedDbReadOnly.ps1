<#
.SYNOPSIS
Read-only hosted PostgreSQL checks using configured user secrets. Emits status labels only; never prints secrets.
Uses psql (no Npgsql / .NET assembly binding in PowerShell).
#>
[CmdletBinding()]
param(
    [string]$UserSecretsPath = (Join-Path $env:APPDATA 'Microsoft\UserSecrets\andril-backend-api-dev\secrets.json'),
    [string]$PsqlPath = $(if (-not [string]::IsNullOrWhiteSpace($env:ANDRIL_PSQL)) { $env:ANDRIL_PSQL } else { 'psql' })
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Get-Command -LiteralPath $PsqlPath -ErrorAction SilentlyContinue)) {
    throw "psql not found at '$PsqlPath'. Set ANDRIL_PSQL to your PostgreSQL bin\psql.exe."
}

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

function Normalize-SslMode([string]$Mode) {
    if ([string]::IsNullOrWhiteSpace($Mode)) { return '' }
    switch -Regex ($Mode.Trim()) {
        '^(?i)verify\s*full$' { return 'verify-full' }
        '^(?i)verify\s*ca$' { return 'verify-ca' }
        '^(?i)prefer$' { return 'prefer' }
        '^(?i)require$' { return 'require' }
        '^(?i)disable$' { return 'disable' }
        default { return $Mode.ToLowerInvariant() }
    }
}

function Format-ConnInfoValue([string]$Value) {
    $normalized = ($Value -replace '\\', '/').Trim()
    if ($normalized -match "[\s']") { return "'" + ($normalized -replace "'", "''") + "'" }
    return $normalized
}

function Parse-ConnectionString([string]$Raw) {
    $builder = [System.Data.Common.DbConnectionStringBuilder]::new()
    $builder.set_ConnectionString($Raw)
    $hostVal = if ($builder.ContainsKey('Host')) { [string]$builder['Host'] }
        elseif ($builder.ContainsKey('Server')) { [string]$builder['Server'] } else { '' }
    $portVal = if ($builder.ContainsKey('Port')) { [string]$builder['Port'] } else { '5432' }
    $dbVal = if ($builder.ContainsKey('Database')) { [string]$builder['Database'] }
        elseif ($builder.ContainsKey('Initial Catalog')) { [string]$builder['Initial Catalog'] } else { '' }
    $userVal = if ($builder.ContainsKey('Username')) { [string]$builder['Username'] }
        elseif ($builder.ContainsKey('User ID')) { [string]$builder['User ID'] } else { '' }
    $passVal = if ($builder.ContainsKey('Password')) { [string]$builder['Password'] } else { $null }
    $passFile = if ($builder.ContainsKey('Passfile')) { [string]$builder['Passfile'] } else { $null }
    $sslRaw = if ($builder.ContainsKey('SSL Mode')) { [string]$builder['SSL Mode'] }
        elseif ($builder.ContainsKey('SslMode')) { [string]$builder['SslMode'] } else { '' }
    $rootCert = if ($builder.ContainsKey('Root Certificate')) { [string]$builder['Root Certificate'] }
        elseif ($builder.ContainsKey('SslRootCert')) { [string]$builder['SslRootCert'] } else { $null }
  [pscustomobject]@{
        Host       = $hostVal
        Port       = $portVal
        Database   = $dbVal
        Username   = $userVal
        Password   = $passVal
        Passfile   = $passFile
        SslMode    = (Normalize-SslMode $sslRaw)
        RootCertificate = $rootCert
    }
}

function Invoke-PsqlScalar([string]$Conn, [string]$Sql) {
    $parts = Parse-ConnectionString $Conn
    if ([string]::IsNullOrWhiteSpace($parts.Host) -or [string]::IsNullOrWhiteSpace($parts.Database) -or [string]::IsNullOrWhiteSpace($parts.Username)) {
        throw 'Connection string missing Host, Database, or Username.'
    }
    $sslClause = if (-not [string]::IsNullOrWhiteSpace($parts.SslMode)) { " sslmode=$($parts.SslMode)" } else { '' }
    $rootClause = if (-not [string]::IsNullOrWhiteSpace($parts.RootCertificate)) {
        " sslrootcert=$(Format-ConnInfoValue $parts.RootCertificate)"
    } else { '' }
    $connInfo = "host=$(Format-ConnInfoValue $parts.Host) port=$($parts.Port) dbname=$(Format-ConnInfoValue $parts.Database) user=$(Format-ConnInfoValue $parts.Username)$sslClause$rootClause"
    if (-not [string]::IsNullOrWhiteSpace($parts.Passfile)) {
        $connInfo += " passfile=$(Format-ConnInfoValue $parts.Passfile)"
    }
    $prevPass = $env:PGPASSWORD
    $prevFile = $env:PGPASSFILE
    try {
        if ($parts.Passfile) { $env:PGPASSFILE = $parts.Passfile; $env:PGPASSWORD = $null }
        elseif ($parts.Password) { $env:PGPASSWORD = $parts.Password }
        else { $env:PGPASSWORD = $null }
        $out = & $PsqlPath '-v' 'ON_ERROR_STOP=1' '-At' '-c' $Sql $connInfo 2>&1
        if ($LASTEXITCODE -ne 0) {
            $msg = ($out | Out-String).Trim()
            $msg = $msg -replace '(?i)password=[^;''"\s]+', 'password=***'
            throw $msg
        }
        return ($out | Out-String).Trim()
    }
    finally {
        $env:PGPASSWORD = $prevPass
        $env:PGPASSFILE = $prevFile
    }
}

$connKeys = @(
    'ConnectionStrings:AndrilAccounts',
    'ConnectionStrings:AndrilMessagingRuntime',
    'ConnectionStrings:AndrilMessagingGrantIssuer',
    'ConnectionStrings:FinancialSessionAuthority',
    'ConnectionStrings:FinancialSessionAuthorityWriter',
    'ConnectionStrings:FinancialSessionRevisionReader',
    'ConnectionStrings:HobbiesGallery',
    'ConnectionStrings:HobbiesCommunity',
    'ConnectionStrings:HobbiesMap',
    'ConnectionStrings:AndrilAccountsGrantIssuer'
)

$projection = Get-ConfigValue 'FinancialAuthority:ProviderSessionProjection'
$parts = $null
if ([string]::IsNullOrWhiteSpace($projection)) {
    Write-Output 'ProviderSessionProjection.Configured : MISSING'
} else {
    $split = $projection.Split('.', 2)
    if ($split.Count -eq 2) {
        $parts = $split
        Write-Output "ProviderSessionProjection.Configured : $($parts[0]).$($parts[1])"
    } else {
        Write-Output 'ProviderSessionProjection.Configured : INVALID_FORMAT'
    }
}

$probeSql = @'
SELECT current_user::text || E'\t' || current_database()::text || E'\t' ||
  COALESCE((SELECT ssl::text FROM pg_stat_ssl WHERE pid = pg_backend_pid()), 'false') || E'\t' ||
  CASE WHEN EXISTS (
    SELECT 1 FROM pg_roles WHERE rolname IN (current_user, session_user)
      AND (rolsuper OR rolbypassrls OR rolcreatedb OR rolcreaterole)
  ) THEN 'privileged' ELSE 'restricted' END;
'@

foreach ($key in $connKeys) {
    $raw = Get-ConfigValue $key
    $label = ($key -replace '^ConnectionStrings:', '')
    if ([string]::IsNullOrWhiteSpace($raw)) {
        Write-Output "DbProbe:$label : SKIPPED_MISSING"
        continue
    }
    try {
        $parsed = Parse-ConnectionString $raw
        $row = Invoke-PsqlScalar $raw $probeSql
        $cells = $row -split "`t", 4
        $user = $cells[0]
        $db = $cells[1]
        $ssl = ($cells[2] -eq 'true' -or $cells[2] -eq 't')
        $leastPriv = ($cells[3] -eq 'restricted')
        $hostVal = $parsed.Host
        $sslMode = if ($hostVal -in @('localhost', '127.0.0.1', '::1')) { 'LOOPBACK' }
            elseif ($parsed.SslMode -ieq 'VerifyFull') { 'VerifyFull' } else { 'OTHER' }

        if (-not $ssl -and $hostVal -notin @('localhost', '127.0.0.1', '::1')) {
            Write-Output "DbProbe:$label : FAIL_SSL_NOT_ACTIVE user=$user db=$db sslMode=$sslMode"
        } elseif (-not $leastPriv) {
            Write-Output "DbProbe:$label : FAIL_PRIVILEGED_ROLE user=$user"
        } else {
            Write-Output "DbProbe:$label : OK user=$user db=$db ssl=$ssl sslMode=$sslMode"
        }

        if ($key -eq 'ConnectionStrings:FinancialSessionAuthority' -and $parts -and $parts.Count -eq 2) {
            $qualified = "$($parts[0]).$($parts[1])(uuid,uuid)"
            $exists = Invoke-PsqlScalar $raw "SELECT to_regprocedure('$qualified') IS NOT NULL;"
            Write-Output "ProviderSessionProjection.HostedExists : $(if ($exists -eq 't') { 'YES' } else { 'NO' })"
            $canExec = Invoke-PsqlScalar $raw "SELECT has_function_privilege(current_user, '$qualified'::regprocedure, 'EXECUTE');"
            Write-Output "ProviderSessionProjection.ExecutePrivilege : $(if ($canExec -eq 't') { 'YES' } else { 'NO' })"
        }
    } catch {
        $detail = $_.Exception.Message
        $detail = $detail -replace '(?i)password=[^;''"\s]+', 'password=***'
        $detail = $detail -replace '(?i)Passfile[^.]*\.', 'Passfile=***'
        if ($detail.Length -gt 160) { $detail = $detail.Substring(0, 160) + '…' }
        Write-Output "DbProbe:$label : FAIL_CONNECT detail=$detail"
    }
}