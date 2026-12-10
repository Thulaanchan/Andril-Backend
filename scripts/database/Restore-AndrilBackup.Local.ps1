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

    [string] $Passfile,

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
$historyPath = "$archive.migration-history.tsv"
if (-not (Test-Path -LiteralPath $historyPath -PathType Leaf)) {
    throw 'All-track migration-history sidecar is required for recovery validation.'
}
$expectedHistory = @(Import-Csv -LiteralPath $historyPath -Delimiter "`t")
$markers = @($expectedHistory | Where-Object { [string]::IsNullOrEmpty($_.migration_id) })
if ($markers.Count -ne 20 -or @($markers | Select-Object -ExpandProperty track -Unique).Count -ne 20) {
    throw 'All-track migration-history sidecar is incomplete or malformed.'
}
$catalogPath = "$archive.catalog.tsv"
if (-not (Test-Path -LiteralPath $catalogPath -PathType Leaf)) {
    throw 'Application catalog sidecar is required for recovery validation.'
}
$expectedCatalog = @(Get-Content -LiteralPath $catalogPath | Select-Object -Skip 1)
if ($expectedCatalog.Count -eq 0) { throw 'Application catalog sidecar is empty.' }
$securityPath = "$archive.security-catalog.tsv"
if (-not (Test-Path -LiteralPath $securityPath -PathType Leaf)) {
    throw 'Security recovery catalog sidecar is required.'
}
$expectedSecurity = @(Get-Content -LiteralPath $securityPath)
if ($expectedSecurity.Count -eq 0) { throw 'Security recovery catalog is empty.' }
$backupManifestPath = "$archive.manifest.json"
if (-not (Test-Path -LiteralPath $backupManifestPath -PathType Leaf)) {
    throw 'Backup manifest is required to bind the security recovery catalog.'
}
$backupManifest = Get-Content -LiteralPath $backupManifestPath -Raw | ConvertFrom-Json
if ($backupManifest.security_catalog_sha256 -cne (Get-FileHash -LiteralPath $securityPath -Algorithm SHA256).Hash.ToLowerInvariant()) {
    throw 'Security recovery catalog checksum differs from the backup manifest.'
}

function Normalize-PolicyLine([string] $Line) {
    $parts = $Line -split "`t", 3
    if ($parts.Count -ne 3 -or $parts[0] -ne 'policy') { return $Line }
    $value = @($parts[2] | ConvertFrom-Json)
    foreach ($index in @(3,4)) {
        if ($null -eq $value[$index]) { continue }
        $source = [string]$value[$index]
        $result = [Text.StringBuilder]::new()
        $quoted = $false
        $space = $false
        for ($i=0; $i -lt $source.Length; $i++) {
            $ch = $source[$i]
            if ($ch -eq "'") {
                if ($space -and $result.Length -gt 0) { [void]$result.Append(' '); $space=$false }
                [void]$result.Append($ch)
                if ($quoted -and $i+1 -lt $source.Length -and $source[$i+1] -eq "'") {
                    [void]$result.Append($source[++$i])
                } else { $quoted = -not $quoted }
            } elseif (-not $quoted -and [char]::IsWhiteSpace($ch)) {
                $space = $true
            } else {
                if ($space -and $result.Length -gt 0) { [void]$result.Append(' '); $space=$false }
                [void]$result.Append($ch)
            }
        }
        $normalized = $result.ToString()
        # pg_dump/pg_restore distributes this varchar[] -> text[] cast over its two
        # constant elements. Both forms were checked over every allowed status and NULL.
        if ($parts[1] -eq 'andril_chat.call_sessions.chat_calls_transition') {
            $normalized = $normalized.Replace(
                "ANY ((ARRAY['accepted'::character varying, 'rejected'::character varying])::text[])",
                "ANY (ARRAY['accepted'::text, 'rejected'::text])")
            $normalized = $normalized.Replace(
                "ANY (ARRAY[('accepted'::character varying)::text, ('rejected'::character varying)::text])",
                "ANY (ARRAY['accepted'::text, 'rejected'::text])")
        }
        $value[$index] = $normalized
    }
    return "$($parts[0])`t$($parts[1])`t$(ConvertTo-Json -InputObject $value -Compress -Depth 10)"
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
if ([string]::IsNullOrWhiteSpace($Passfile) -or -not [IO.Path]::IsPathFullyQualified($Passfile)) {
    throw 'RestoreNow requires an absolute protected Passfile path.'
}
$passfilePath = (Resolve-Path -LiteralPath $Passfile -ErrorAction Stop).Path
if ($passfilePath -match '(?i)[\\/](OneDrive|Dropbox|Google Drive|Develop)[\\/]') {
    throw 'Passfile must be outside Git and synchronized folders.'
}

$savedPgEnvironment = Save-PgEnvironment
try {
    Clear-PgEnvironment
    $env:PGPASSFILE = $passfilePath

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
    $databaseCheck = & $psql -X --no-password --set=ON_ERROR_STOP=1 --tuples-only --no-align `
        --host $TargetHost --port $Port --username $DatabaseUser --dbname postgres `
        --command $databaseCheckSql
    $databaseCheckExit = $LASTEXITCODE
    if ($databaseCheckExit -ne 0 -or ($databaseCheck -join '').Trim() -ne 'LOCAL_SOURCE_AND_NEW_TARGET_CONFIRMED') {
        throw 'Local maintenance-database preflight failed. No database was created.'
    }

    & $createdb --no-password --host $TargetHost --port $Port --username $DatabaseUser `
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
    $emptyCheck = & $psql -X --no-password --set=ON_ERROR_STOP=1 --tuples-only --no-align `
        --host $TargetHost --port $Port --username $DatabaseUser --dbname $TargetDatabase `
        --command $emptyCheckSql
    $emptyCheckExit = $LASTEXITCODE
    if ($emptyCheckExit -ne 0 -or ($emptyCheck -join '').Trim() -ne 'LOCAL_FRESH_TARGET_CONFIRMED') {
        throw "Fresh local target preflight failed. Database '$TargetDatabase' was created but no restore was run."
    }

    & $pgRestore --no-password --exit-on-error --single-transaction --verbose `
        --host $TargetHost --port $Port `
        --username $DatabaseUser --dbname $TargetDatabase $archive
    $restoreExit = $LASTEXITCODE
    if ($restoreExit -ne 0) {
        throw "pg_restore failed with exit code $restoreExit. The newly created local database was retained for inspection; no drop was attempted."
    }

    $tables = @{
        Accounts='andril_identity.__EFMigrationsHistory'; Economy='andril_economy.__EFMigrationsHistory_Economy';
        FinancialAuthority='andril_security_authority.__EFMigrationsHistory_Authority';
        Social='andril_social.__EFMigrationsHistory_Social'; SocialRuntime='andril_social.__EFMigrationsHistory_SocialRuntime';
        Groups='andril_groups.__EFMigrationsHistory_Groups'; Learning='andril_learning.__EFMigrationsHistory_Learning';
        LearningCatalogue='andril_learning.__EFMigrationsHistory_LearningCatalogue';
        LearningCircles='andril_learning.__EFMigrationsHistory_LearningCircles';
        LearningPeerActivities='andril_learning.__EFMigrationsHistory_LearningPeers';
        LearningPrivateActivities='andril_learning.__EFMigrationsHistory_LearningPrivateActivities';
        LearningPublications='andril_learning.__EFMigrationsHistory_LearningPublications';
        LearningXpRead='andril_learning.__EFMigrationsHistory_LearningXpRead';
        LearningAi='andril_ai.__EFMigrationsHistory_AI'; Diary='andril_diary.__EFMigrationsHistory_Diary';
        HobbiesGallery='andril_hobbies.__EFMigrationsHistory_Gallery'; HobbiesMap='andril_hobbies.__EFMigrationsHistory_Map';
        HobbiesCommunity='andril_hobbies.__EFMigrationsHistory_HobbiesCommunity';
        MessagingStore='andril_chat.__EFMigrationsHistory_Messaging';
        Notifications='andril_notifications.__EFMigrationsHistory_Notifications'
    }
    foreach ($marker in $markers) {
        if (-not $tables.ContainsKey($marker.track)) { throw 'Unknown history track in sidecar.' }
        $parts = $tables[$marker.track].Split('.')
        $qualified = '"' + $parts[0] + '"."' + $parts[1] + '"'
        $present = & $psql -X --no-password --set=ON_ERROR_STOP=1 --tuples-only --no-align `
            --host $TargetHost --port $Port --username $DatabaseUser --dbname $TargetDatabase `
            --command "SELECT to_regclass('$qualified') IS NOT NULL;"
        if ($LASTEXITCODE -ne 0) { throw "Could not inspect restored $($marker.track) history." }
        $status = if (($present -join '').Trim() -eq 't') { 'present' } else { 'missing' }
        if ($status -ne $marker.status) { throw "Restored $($marker.track) history status differs from backup." }
        if ($status -eq 'missing') { continue }
        $actualIds = @(& $psql -X --no-password --set=ON_ERROR_STOP=1 --tuples-only --no-align `
            --host $TargetHost --port $Port --username $DatabaseUser --dbname $TargetDatabase `
            --command "SELECT `"MigrationId`" FROM $qualified ORDER BY `"MigrationId`";")
        if ($LASTEXITCODE -ne 0) { throw "Could not read restored $($marker.track) history." }
        $expectedIds = @($expectedHistory | Where-Object { $_.track -eq $marker.track -and $_.migration_id } | Select-Object -ExpandProperty migration_id)
        if (($actualIds -join "`n") -cne ($expectedIds -join "`n")) {
            throw "Restored $($marker.track) migration IDs differ from backup."
        }
    }
    Write-Host 'All 20 restored migration-history tracks match the backup sidecar.'
    $catalogSql = @'
SELECT n.nspname || '|' ||
       (SELECT count(*) FROM pg_class c WHERE c.relnamespace=n.oid AND c.relkind IN ('r','p')) || '|' ||
       (SELECT count(*) FROM pg_class c WHERE c.relnamespace=n.oid AND c.relkind='i') || '|' ||
       (SELECT count(*) FROM pg_constraint c WHERE c.connamespace=n.oid) || '|' ||
       (SELECT count(*) FROM pg_class c WHERE c.relnamespace=n.oid AND c.relkind IN ('r','p') AND c.relrowsecurity) || '|' ||
       (SELECT count(*) FROM pg_class c WHERE c.relnamespace=n.oid AND c.relkind IN ('r','p') AND c.relforcerowsecurity)
FROM pg_namespace n WHERE n.nspname LIKE 'andril\_%' ESCAPE '\'
ORDER BY n.nspname;
'@
    $actualCatalog = @(& $psql -X --no-password --set=ON_ERROR_STOP=1 --tuples-only --no-align `
        --host $TargetHost --port $Port --username $DatabaseUser --dbname $TargetDatabase `
        --command $catalogSql)
    if ($LASTEXITCODE -ne 0 -or ($actualCatalog -join "`n") -cne ($expectedCatalog -join "`n")) {
        throw 'Restored application catalog counts differ from backup. Keep the target for inspection.'
    }
    Write-Host "Application schema and catalog counts match ($($actualCatalog.Count) schemas)."
    # pg_restore can omit an owner's explicit sequence SELECT/UPDATE ACL while retaining
    # ownership. Reapply only the owner's privileges recorded in the checksummed sidecar.
    $securitySql = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'security-recovery-catalog-readonly.sql') -Raw
    $beforeSecurity = @(& $psql -X --no-password --set=ON_ERROR_STOP=1 --tuples-only --no-align `
        --host $TargetHost --port $Port --username $DatabaseUser --dbname $TargetDatabase `
        --command $securitySql)
    if ($LASTEXITCODE -ne 0) { throw 'Could not inspect restored security before ACL repair.' }
    foreach ($entry in $expectedSecurity) {
        $parts = $entry -split "`t", 3
        if ($parts.Count -ne 3 -or $parts[0] -ne 'relation') { continue }
        $value = @($parts[2] | ConvertFrom-Json)
        if ($value[0] -ne 'S') { continue }
        $name = $parts[1] -split '\.', 2
        $owner = [string]$value[1]
        if ($name.Count -ne 2 -or $name[0] -cnotmatch '^[a-z_][a-z0-9_]*$' -or
            $name[1] -cnotmatch '^[a-z_][a-z0-9_]*$' -or $owner -cnotmatch '^[a-z_][a-z0-9_]*$') {
            throw 'Unsafe sequence or owner identifier in security sidecar.'
        }
        $actualEntry = @($beforeSecurity | Where-Object { $_.StartsWith("relation`t$($parts[1])`t") }) | Select-Object -First 1
        if (-not $actualEntry) { throw 'Restored sequence is absent.' }
        $actualParts = $actualEntry -split "`t", 3
        $actualValue = @($actualParts[2] | ConvertFrom-Json)
        foreach ($grant in @($value[2])) {
            if ($grant[0] -cne $owner -or $grant[1] -cne $owner -or
                $grant[2] -cnotin @('SELECT','UPDATE','USAGE')) { continue }
            $present = @($actualValue[2] | Where-Object {
                $_[0] -ceq $owner -and $_[1] -ceq $owner -and $_[2] -ceq $grant[2] -and $_[3] -eq $grant[3]
            }).Count -gt 0
            if ($present) { continue }
            $grantSql = "SET ROLE `"$owner`"; GRANT $($grant[2]) ON SEQUENCE `"$($name[0])`".`"$($name[1])`" TO `"$owner`""
            if ($grant[3] -eq $true) { $grantSql += ' WITH GRANT OPTION' }
            $grantSql += '; RESET ROLE'
            & $psql -X --no-password --set=ON_ERROR_STOP=1 --quiet `
                --host $TargetHost --port $Port --username $DatabaseUser --dbname $TargetDatabase `
                --command "$grantSql;"
            if ($LASTEXITCODE -ne 0) { throw 'Could not restore owner sequence privilege.' }
        }
    }
    $actualSecurity = @(& $psql -X --no-password --set=ON_ERROR_STOP=1 --tuples-only --no-align `
        --host $TargetHost --port $Port --username $DatabaseUser --dbname $TargetDatabase `
        --command $securitySql)
    $canonicalExpected = @($expectedSecurity | ForEach-Object { Normalize-PolicyLine $_ })
    $canonicalActual = @($actualSecurity | ForEach-Object { Normalize-PolicyLine $_ })
    if ($LASTEXITCODE -ne 0 -or ($canonicalActual -join "`n") -cne ($canonicalExpected -join "`n")) {
        $differences = @(Compare-Object -ReferenceObject $canonicalExpected -DifferenceObject $canonicalActual | Select-Object -First 8 | ForEach-Object {
            $parts = $_.InputObject -split "`t", 3
            "$($_.SideIndicator):$($parts[0]):$($parts[1])"
        })
        $policyKey = "policy`tandril_chat.call_sessions.chat_calls_transition`t"
        $expectedPolicy = @($canonicalExpected | Where-Object { $_.StartsWith($policyKey) }) | Select-Object -First 1
        $actualPolicy = @($canonicalActual | Where-Object { $_.StartsWith($policyKey) }) | Select-Object -First 1
        $firstDifference = 0
        while ($firstDifference -lt [Math]::Min($expectedPolicy.Length,$actualPolicy.Length) -and
               $expectedPolicy[$firstDifference] -ceq $actualPolicy[$firstDifference]) { $firstDifference++ }
        $offset = [Math]::Max(0,$firstDifference-30)
        $expectedFragment = $expectedPolicy.Substring($offset,[Math]::Min(100,$expectedPolicy.Length-$offset))
        $actualFragment = $actualPolicy.Substring($offset,[Math]::Min(100,$actualPolicy.Length-$offset))
        throw "Restored security catalog differs from backup: $($differences -join ', '); policy offset=$firstDifference expected=$expectedFragment actual=$actualFragment"
    }
    Write-Host "Security recovery catalog matches ($($actualSecurity.Count) rows)."
    Write-Host "Local restore completed to '$TargetDatabase'. It was not dropped. Review and retain recovery-test evidence before cleanup."
}
finally {
    Restore-PgEnvironment $savedPgEnvironment
}
