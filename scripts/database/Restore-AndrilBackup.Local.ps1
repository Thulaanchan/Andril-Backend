[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $ArchivePath,

    [Parameter(Mandatory)]
    [string] $DatabaseUser,

    [Parameter(Mandatory)]
    [ValidatePattern('^andril_restore_test_[0-9a-f]{32}$')]
    [string] $TargetDatabase,

    [ValidateSet('127.0.0.1', '::1')]
    [string] $TargetHost = '127.0.0.1',

    [ValidateRange(1, 65535)]
    [int] $Port = 5432,

    [switch] $RestoreNow,

    [switch] $ArchiveReviewed,

    [switch] $ConfirmDisposableTarget
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Resolve-PgTool {
    param([Parameter(Mandatory)][string] $Name)

    $command = Get-Command $Name -CommandType Application -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($null -eq $command) {
        throw "$Name was not found on PATH. Install PostgreSQL 17 client tools and open a new shell."
    }

    $versionOutput = & $command.Source --version 2>&1
    $versionExit = $LASTEXITCODE
    $versionText = ($versionOutput | ForEach-Object { $_.ToString() }) -join ' '
    if ($versionExit -ne 0 -or $versionText -notmatch '\b17\.\d+') {
        throw "$Name must be PostgreSQL 17. Found: $versionText"
    }

    Write-Host "$Name`: $versionText"
    return $command.Source
}

function Save-PgEnvironment {
    $snapshot = @{}
    foreach ($entry in Get-ChildItem Env: | Where-Object { $_.Name -match '^PG' }) {
        $snapshot[$entry.Name] = $entry.Value
    }
    return $snapshot
}

function Clear-PgEnvironment {
    foreach ($entry in Get-ChildItem Env: | Where-Object { $_.Name -match '^PG' }) {
        Remove-Item -LiteralPath "Env:$($entry.Name)"
    }
}

function Restore-PgEnvironment {
    param([hashtable] $Snapshot)

    Clear-PgEnvironment
    foreach ($name in $Snapshot.Keys) {
        Set-Item -LiteralPath "Env:$name" -Value $Snapshot[$name]
    }
}

if ($DatabaseUser -notmatch '^[A-Za-z0-9_.-]+$') {
    throw 'DatabaseUser contains unsupported characters.'
}

$archive = (Resolve-Path -LiteralPath $ArchivePath -ErrorAction Stop).Path
$checksumPath = "$archive.sha256"
if (-not (Test-Path -LiteralPath $checksumPath -PathType Leaf)) {
    throw "Checksum sidecar not found: $checksumPath"
}
$expectedHashMatch = [regex]::Match((Get-Content -LiteralPath $checksumPath -Raw), '^(?<hash>[A-Fa-f0-9]{64})\s{2}')
if (-not $expectedHashMatch.Success) {
    throw 'Checksum sidecar is malformed.'
}
$expectedHash = $expectedHashMatch.Groups['hash'].Value.ToLowerInvariant()
$actualHash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actualHash -ne $expectedHash) {
    throw 'Archive SHA-256 does not match its sidecar. Stop and reacquire the backup.'
}

$pgRestore = Resolve-PgTool 'pg_restore.exe'
$psql = Resolve-PgTool 'psql.exe'
$createdb = Resolve-PgTool 'createdb.exe'
$toc = & $pgRestore --list $archive
$tocExit = $LASTEXITCODE
if ($tocExit -ne 0 -or $toc.Count -eq 0) {
    throw "pg_restore could not read the archive table of contents (exit $tocExit)."
}
Write-Host "Archive SHA-256 verified: $actualHash"
Write-Host 'Archive TOC follows. Review it before any restore:'
$toc | ForEach-Object { Write-Host $_ }

if (-not $RestoreNow) {
    Write-Host 'Validation only: no database connection, database creation, or restore was attempted.'
    Write-Host 'After reviewing the TOC and confirming an isolated local PostgreSQL 17 instance, rerun with -RestoreNow -ArchiveReviewed -ConfirmDisposableTarget.'
    return
}
if (-not $ArchiveReviewed -or -not $ConfirmDisposableTarget) {
    throw 'Restore requires both -ArchiveReviewed and -ConfirmDisposableTarget.'
}

$savedPgEnvironment = Save-PgEnvironment
try {
    Clear-PgEnvironment

    $databaseCheckSql = @"
SELECT CASE
    WHEN current_database() = 'postgres'
     AND inet_server_addr() = '$TargetHost'::inet
     AND current_setting('server_version_num')::integer / 10000 = 17
     AND NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = '$TargetDatabase')
    THEN 'LOCAL_SOURCE_AND_NEW_TARGET_CONFIRMED'
    ELSE 'STOP_WRONG_ENDPOINT_OR_TARGET_ALREADY_EXISTS'
END;
"@
    $databaseCheck = & $psql -X -W --set=ON_ERROR_STOP=1 --tuples-only --no-align `
        --host $TargetHost --port $Port --username $DatabaseUser --dbname postgres `
        --command $databaseCheckSql
    $databaseCheckExit = $LASTEXITCODE
    if ($databaseCheckExit -ne 0 -or ($databaseCheck -join '').Trim() -ne 'LOCAL_SOURCE_AND_NEW_TARGET_CONFIRMED') {
        throw 'Local maintenance-database preflight failed. No database was created.'
    }

    & $createdb --password --host $TargetHost --port $Port --username $DatabaseUser `
        --template template0 $TargetDatabase
    $createExit = $LASTEXITCODE
    if ($createExit -ne 0) {
        throw "Could not create the fresh local restore database (createdb exit $createExit)."
    }

    $emptyCheckSql = @"
SELECT CASE
    WHEN current_database() = '$TargetDatabase'
     AND inet_server_addr() = '$TargetHost'::inet
     AND current_setting('server_version_num')::integer / 10000 = 17
     AND NOT EXISTS (
         SELECT 1 FROM pg_namespace
         WHERE nspname NOT IN ('pg_catalog', 'information_schema', 'public')
           AND left(nspname, 3) <> 'pg_'
     )
     AND NOT EXISTS (
         SELECT 1 FROM pg_class c
         JOIN pg_namespace n ON n.oid = c.relnamespace
         WHERE n.nspname NOT IN ('pg_catalog', 'information_schema')
           AND left(n.nspname, 3) <> 'pg_'
     )
    THEN 'LOCAL_FRESH_TARGET_CONFIRMED'
    ELSE 'STOP_TARGET_NOT_FRESH_OR_WRONG_ENDPOINT'
END;
"@
    $emptyCheck = & $psql -X -W --set=ON_ERROR_STOP=1 --tuples-only --no-align `
        --host $TargetHost --port $Port --username $DatabaseUser --dbname $TargetDatabase `
        --command $emptyCheckSql
    $emptyCheckExit = $LASTEXITCODE
    if ($emptyCheckExit -ne 0 -or ($emptyCheck -join '').Trim() -ne 'LOCAL_FRESH_TARGET_CONFIRMED') {
        throw "Fresh local target preflight failed. Database '$TargetDatabase' was created but no restore was run."
    }

    & $pgRestore --password --exit-on-error --single-transaction --verbose `
        --no-owner --no-privileges --host $TargetHost --port $Port `
        --username $DatabaseUser --dbname $TargetDatabase $archive
    $restoreExit = $LASTEXITCODE
    if ($restoreExit -ne 0) {
        throw "pg_restore failed with exit code $restoreExit. The newly created local database was retained for inspection; no drop was attempted."
    }

    $verifySql = @'
SELECT current_database() AS database_name,
       current_setting('server_version') AS server_version,
       inet_server_addr() AS server_address;
SELECT migration_id, product_version
FROM andril_identity."__EFMigrationsHistory"
ORDER BY migration_id;
'@
    $verify = & $psql -X -W --set=ON_ERROR_STOP=1 `
        --host $TargetHost --port $Port --username $DatabaseUser --dbname $TargetDatabase `
        --command $verifySql
    $verifyExit = $LASTEXITCODE
    if ($verifyExit -ne 0) {
        throw "Post-restore verification query failed (psql exit $verifyExit). The local test database was retained."
    }
    $verify | ForEach-Object { Write-Host $_ }
    Write-Host "Local restore completed to '$TargetDatabase'. It was not dropped. Review and retain recovery-test evidence before cleanup."
}
finally {
    Restore-PgEnvironment $savedPgEnvironment
}
