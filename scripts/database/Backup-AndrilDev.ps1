[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $DatabaseHost,

    [ValidateRange(1, 65535)]
    [int] $Port = 5432,

    [Parameter(Mandatory)]
    [string] $DatabaseUser,

    [Parameter(Mandatory)]
    [string] $SslRootCert,

    [Parameter(Mandatory)]
    [string] $OutputDirectory,

    [switch] $CreateBackup
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$databaseName = 'andril_dev'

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

if ($DatabaseHost -notmatch '^[A-Za-z0-9][A-Za-z0-9.-]*$') {
    throw 'DatabaseHost must be the DNS hostname shown by the approved database connection details.'
}
if ($DatabaseUser -notmatch '^[A-Za-z0-9_.-]+$') {
    throw 'DatabaseUser contains unsupported characters.'
}

$pgDump = Resolve-PgTool 'pg_dump.exe'
$pgRestore = Resolve-PgTool 'pg_restore.exe'
$psql = Resolve-PgTool 'psql.exe'

$certificate = (Resolve-Path -LiteralPath $SslRootCert -ErrorAction Stop).Path
$output = (Resolve-Path -LiteralPath $OutputDirectory -ErrorAction Stop).Path
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$repoPrefix = $repoRoot.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
$outputFull = [IO.Path]::GetFullPath($output)
if ($outputFull.Equals($repoRoot, [StringComparison]::OrdinalIgnoreCase) -or
    $outputFull.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputDirectory must be outside the Git repository. Use encrypted, access-controlled storage.'
}

$stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ')
$archive = Join-Path $outputFull "andril-dev-$stamp.pgdump"
$partial = "$archive.partial"
$tocPath = "$archive.toc.txt"
$historyPath = "$archive.accounts-history.txt"
$checksumPath = "$archive.sha256"
$manifestPath = "$archive.manifest.json"
foreach ($path in @($archive, $partial, $tocPath, $historyPath, $checksumPath, $manifestPath)) {
    if (Test-Path -LiteralPath $path) {
        throw "Refusing to overwrite an existing file: $path"
    }
}

if (-not $CreateBackup) {
    Write-Host 'Preflight only: no database connection or backup was attempted.'
    Write-Host 'After reviewing the source endpoint and output location, add -CreateBackup to create the archive.'
    return
}

$savedPgEnvironment = Save-PgEnvironment
$completed = $false
try {
    Clear-PgEnvironment
    $env:PGSSLMODE = 'verify-full'
    $env:PGSSLROOTCERT = $certificate
    $env:PGCONNECT_TIMEOUT = '15'

    $probeSql = "SELECT current_database() || '|' || current_setting('server_version') || '|' || COALESCE(inet_server_addr()::text, 'local');"
    $probe = & $psql -X -W --set=ON_ERROR_STOP=1 --tuples-only --no-align `
        --host $DatabaseHost --port $Port --username $DatabaseUser --dbname $databaseName `
        --command $probeSql
    $probeExit = $LASTEXITCODE
    if ($probeExit -ne 0) {
        throw "Source connection preflight failed (psql exit $probeExit). No backup was made."
    }

    $probeText = ($probe -join '').Trim()
    $probeParts = $probeText -split '\|', 3
    if ($probeParts.Count -ne 3 -or $probeParts[0] -ne $databaseName) {
        throw "Connected database did not match '$databaseName'. No backup was made. Probe: $probeText"
    }
    Write-Host "Verified source database and server version: $($probeParts[0]) / $($probeParts[1])"

    $historySql = 'SELECT migration_id, product_version FROM andril_identity."__EFMigrationsHistory" ORDER BY migration_id;'
    $history = & $psql -X -W --set=ON_ERROR_STOP=1 --tuples-only --no-align `
        --host $DatabaseHost --port $Port --username $DatabaseUser --dbname $databaseName `
        --command $historySql
    $historyExit = $LASTEXITCODE
    if ($historyExit -ne 0) {
        throw "Could not capture the Accounts migration-history inventory (psql exit $historyExit). No backup was made."
    }
    $historyRows = @($history | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($historyRows.Count -ne 7) {
        Write-Warning "The supplied M2 baseline is 7 deployed Accounts migrations; this source currently reports $($historyRows.Count). Review the difference before accepting the backup."
    }

    & $pgDump --format=custom --verbose --file $partial `
        --host $DatabaseHost --port $Port --username $DatabaseUser --dbname $databaseName --password
    $dumpExit = $LASTEXITCODE
    if ($dumpExit -ne 0) {
        throw "pg_dump failed with exit code $dumpExit. Review its warnings; no final archive was published."
    }
    if (-not (Test-Path -LiteralPath $partial) -or (Get-Item -LiteralPath $partial).Length -le 0) {
        throw 'pg_dump did not produce a non-empty archive.'
    }

    $toc = & $pgRestore --list $partial
    $tocExit = $LASTEXITCODE
    if ($tocExit -ne 0 -or $toc.Count -eq 0) {
        throw "pg_restore could not read the archive table of contents (exit $tocExit)."
    }

    $partialTocPath = "$partial.toc.txt"
    $partialHistoryPath = "$partial.accounts-history.txt"
    $toc | Set-Content -LiteralPath $partialTocPath -Encoding utf8
    $historyRows | Set-Content -LiteralPath $partialHistoryPath -Encoding utf8
    $hash = (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash.ToLowerInvariant()
    Move-Item -LiteralPath $partial -Destination $archive
    Move-Item -LiteralPath $partialTocPath -Destination $tocPath
    Move-Item -LiteralPath $partialHistoryPath -Destination $historyPath
    Set-Content -LiteralPath $checksumPath -Value "$hash  $(Split-Path -Leaf $archive)" -Encoding ascii

    $manifest = [ordered]@{
        created_utc = [DateTime]::UtcNow.ToString('o')
        database = $databaseName
        endpoint_host = $DatabaseHost
        archive_format = 'PostgreSQL custom (-Fc), unfiltered database dump'
        postgresql_client_major = 17
        archive_sha256 = $hash
        accounts_history_rows = $historyRows.Count
        validation = 'Non-empty archive; pg_restore --list succeeded; see adjacent TOC file.'
        migration_history_note = 'Database history rows reflect migrations deployed at dump time. Migration source files remain in the repository.'
        m2_accounts_history_context = '7 deployed Accounts history entries; 14 Accounts source migration files in the repository audit, per M2-P1D review input.'
        credentials_in_manifest = $false
    }
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestPath -Encoding utf8

    $completed = $true
    Write-Host "Backup archive: $archive"
    Write-Host "SHA-256:       $checksumPath"
    Write-Host "TOC:           $tocPath"
    Write-Host "Accounts history: $historyPath ($($historyRows.Count) rows)"
    Write-Host "Manifest:      $manifestPath"
    Write-Warning 'Review pg_dump warnings and confirm the archive contains all required application schemas before M2 acceptance.'
}
finally {
    Restore-PgEnvironment $savedPgEnvironment
    if (-not $completed) {
        foreach ($path in @($partial, "$partial.toc.txt", "$partial.accounts-history.txt")) {
            if (Test-Path -LiteralPath $path) {
                Remove-Item -LiteralPath $path -Force
            }
        }
    }
}
