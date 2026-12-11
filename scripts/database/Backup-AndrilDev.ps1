[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[A-Za-z_][A-Za-z0-9_]{0,62}$')]
    [string] $DatabaseName,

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

    [string] $Passfile,

    [switch] $CreateBackup,

    [switch] $LocalTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$databaseName = $DatabaseName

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
if ($LocalTest -and ($DatabaseHost -ne '127.0.0.1' -or $Port -ne 55437 -or
    $DatabaseUser -ne 'andril_rehearsal' -or
    $DatabaseName -cnotmatch '^andril_rehearsal_[a-z0-9_]{1,45}$')) {
    throw 'LocalTest requires the isolated cluster and a disposable rehearsal database.'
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
$archive = Join-Path $outputFull "$databaseName-$stamp.pgdump"
$partial = "$archive.partial"
$tocPath = "$archive.toc.txt"
$historyPath = "$archive.accounts-history.txt"
$allHistoryPath = "$archive.migration-history.tsv"
$catalogPath = "$archive.catalog.tsv"
$securityPath = "$archive.security-catalog.tsv"
$checksumPath = "$archive.sha256"
$manifestPath = "$archive.manifest.json"
foreach ($path in @($archive, $partial, $tocPath, $historyPath, $allHistoryPath, $catalogPath, $securityPath, $checksumPath, $manifestPath)) {
    if (Test-Path -LiteralPath $path) {
        throw "Refusing to overwrite an existing file: $path"
    }
}

if (-not $CreateBackup) {
    Write-Host 'Preflight only: no database connection or backup was attempted.'
    Write-Host 'After reviewing the source endpoint and output location, add -CreateBackup to create the archive.'
    return
}

if ([string]::IsNullOrWhiteSpace($Passfile) -or -not [IO.Path]::IsPathFullyQualified($Passfile)) {
    throw 'CreateBackup requires an absolute protected Passfile path.'
}
$passfilePath = (Resolve-Path -LiteralPath $Passfile -ErrorAction Stop).Path
if ($passfilePath -match '(?i)[\\/](OneDrive|Dropbox|Google Drive)[\\/]' -or
    $passfilePath.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Passfile must be outside Git and synchronized folders.'
}
if ($outputFull -match '(?i)[\\/](OneDrive|Dropbox|Google Drive)[\\/]') {
    throw 'OutputDirectory must be outside synchronized folders.'
}
if (-not $IsWindows) { throw 'Protected backup destination ACL validation requires Windows.' }
$currentSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
$systemSid = [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::LocalSystemSid, $null)
$adminSid = [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)
foreach ($protectedPath in @($outputFull, $passfilePath)) {
    foreach ($rule in (Get-Acl -LiteralPath $protectedPath).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and
            ($rule.FileSystemRights -band [Security.AccessControl.FileSystemRights]::ReadData) -and
            $rule.IdentityReference -ne $currentSid -and
            $rule.IdentityReference -ne $systemSid -and
            $rule.IdentityReference -ne $adminSid) {
            throw 'Backup output or passfile ACL permits another principal to read it.'
        }
    }
}

$savedPgEnvironment = Save-PgEnvironment
$completed = $false
try {
    Clear-PgEnvironment
    $env:PGSSLMODE = if ($LocalTest) { 'disable' } else { 'verify-full' }
    if (-not $LocalTest) { $env:PGSSLROOTCERT = $certificate }
    $env:PGCONNECT_TIMEOUT = '15'
    $env:PGPASSFILE = $passfilePath

    $probeSql = "SELECT current_database() || '|' || current_setting('server_version') || '|' || COALESCE(inet_server_addr()::text, 'local');"
    $probe = & $psql -X --no-password --set=ON_ERROR_STOP=1 --tuples-only --no-align `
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

    $historySql = 'SELECT "MigrationId", "ProductVersion" FROM andril_identity."__EFMigrationsHistory" ORDER BY "MigrationId";'
    $history = & $psql -X --no-password --set=ON_ERROR_STOP=1 --tuples-only --no-align `
        --host $DatabaseHost --port $Port --username $DatabaseUser --dbname $databaseName `
        --command $historySql
    $historyExit = $LASTEXITCODE
    if ($historyExit -ne 0) {
        throw "Could not capture the Accounts migration-history inventory (psql exit $historyExit). No backup was made."
    }
    $historyRows = @($history | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($historyRows.Count -eq 0) {
        throw 'Accounts migration history is empty; stop and review the source database.'
    }

    $tracks = @(
        @('Accounts','andril_identity','__EFMigrationsHistory'),
        @('Economy','andril_economy','__EFMigrationsHistory_Economy'),
        @('FinancialAuthority','andril_security_authority','__EFMigrationsHistory_Authority'),
        @('Social','andril_social','__EFMigrationsHistory_Social'),
        @('SocialRuntime','andril_social','__EFMigrationsHistory_SocialRuntime'),
        @('Groups','andril_groups','__EFMigrationsHistory_Groups'),
        @('Learning','andril_learning','__EFMigrationsHistory_Learning'),
        @('LearningCatalogue','andril_learning','__EFMigrationsHistory_LearningCatalogue'),
        @('LearningCircles','andril_learning','__EFMigrationsHistory_LearningCircles'),
        @('LearningPeerActivities','andril_learning','__EFMigrationsHistory_LearningPeers'),
        @('LearningPrivateActivities','andril_learning','__EFMigrationsHistory_LearningPrivateActivities'),
        @('LearningPublications','andril_learning','__EFMigrationsHistory_LearningPublications'),
        @('LearningXpRead','andril_learning','__EFMigrationsHistory_LearningXpRead'),
        @('LearningAi','andril_ai','__EFMigrationsHistory_AI'),
        @('Diary','andril_diary','__EFMigrationsHistory_Diary'),
        @('HobbiesGallery','andril_hobbies','__EFMigrationsHistory_Gallery'),
        @('HobbiesMap','andril_hobbies','__EFMigrationsHistory_Map'),
        @('HobbiesCommunity','andril_hobbies','__EFMigrationsHistory_HobbiesCommunity'),
        @('MessagingStore','andril_chat','__EFMigrationsHistory_Messaging'),
        @('Notifications','andril_notifications','__EFMigrationsHistory_Notifications')
    )
    $allHistory = [Collections.Generic.List[string]]::new()
    $allHistory.Add("track`tstatus`tmigration_id")
    foreach ($track in $tracks) {
        $qualified = '"' + $track[1] + '"."' + $track[2] + '"'
        $existsSql = "SELECT to_regclass('$qualified') IS NOT NULL;"
        $exists = & $psql -X --no-password --set=ON_ERROR_STOP=1 --tuples-only --no-align `
            --host $DatabaseHost --port $Port --username $DatabaseUser --dbname $databaseName `
            --command $existsSql
        if ($LASTEXITCODE -ne 0) { throw "History inventory probe failed for $($track[0])." }
        if (($exists -join '').Trim() -ne 't') {
            throw "Required migration history table is missing for track $($track[0]) ($qualified)."
        }
        $allHistory.Add("$($track[0])`tpresent`t")
        $rows = & $psql -X --no-password --set=ON_ERROR_STOP=1 --tuples-only --no-align `
            --host $DatabaseHost --port $Port --username $DatabaseUser --dbname $databaseName `
            --command "SELECT `"MigrationId`" FROM $qualified ORDER BY `"MigrationId`";"
        if ($LASTEXITCODE -ne 0) { throw "History inventory read failed for $($track[0])." }
        foreach ($id in @($rows | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })) {
            $allHistory.Add("$($track[0])`tpresent`t$id")
        }
    }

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
    $catalogRows = @(& $psql -X --no-password --set=ON_ERROR_STOP=1 --tuples-only --no-align `
        --host $DatabaseHost --port $Port --username $DatabaseUser --dbname $databaseName `
        --command $catalogSql)
    if ($LASTEXITCODE -ne 0 -or $catalogRows.Count -eq 0) {
        throw 'Could not capture application catalog inventory.'
    }
    $securitySql = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'security-recovery-catalog-readonly.sql') -Raw
    $securityRows = @(& $psql -X --no-password --set=ON_ERROR_STOP=1 --tuples-only --no-align `
        --host $DatabaseHost --port $Port --username $DatabaseUser --dbname $databaseName `
        --command $securitySql)
    if ($LASTEXITCODE -ne 0 -or $securityRows.Count -eq 0) {
        throw 'Could not capture security recovery catalog.'
    }

    & $pgDump --format=custom --verbose --file $partial `
        --host $DatabaseHost --port $Port --username $DatabaseUser --dbname $databaseName --no-password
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
    $partialAllHistoryPath = "$partial.migration-history.tsv"
    $partialCatalogPath = "$partial.catalog.tsv"
    $partialSecurityPath = "$partial.security-catalog.tsv"
    $toc | Set-Content -LiteralPath $partialTocPath -Encoding utf8
    $historyRows | Set-Content -LiteralPath $partialHistoryPath -Encoding utf8
    $allHistory | Set-Content -LiteralPath $partialAllHistoryPath -Encoding utf8
    @('schema|tables|indexes|constraints|rls_tables|force_rls_tables') + $catalogRows |
        Set-Content -LiteralPath $partialCatalogPath -Encoding utf8
    $securityRows | Set-Content -LiteralPath $partialSecurityPath -Encoding utf8
    $hash = (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash.ToLowerInvariant()
    Move-Item -LiteralPath $partial -Destination $archive
    Move-Item -LiteralPath $partialTocPath -Destination $tocPath
    Move-Item -LiteralPath $partialHistoryPath -Destination $historyPath
    Move-Item -LiteralPath $partialAllHistoryPath -Destination $allHistoryPath
    Move-Item -LiteralPath $partialCatalogPath -Destination $catalogPath
    Move-Item -LiteralPath $partialSecurityPath -Destination $securityPath
    Set-Content -LiteralPath $checksumPath -Value "$hash  $(Split-Path -Leaf $archive)" -Encoding ascii

    $manifest = [ordered]@{
        created_utc = [DateTime]::UtcNow.ToString('o')
        database = $databaseName
        endpoint_host = $DatabaseHost
        archive_format = 'PostgreSQL custom (-Fc), unfiltered database dump'
        postgresql_client_major = 17
        archive_sha256 = $hash
        accounts_history_rows = $historyRows.Count
        migration_tracks_inventory = $tracks.Count
        migration_history_rows = $allHistory.Count - 1
        application_schema_rows = $catalogRows.Count
        security_catalog_rows = $securityRows.Count
        security_catalog_sha256 = (Get-FileHash -LiteralPath $securityPath -Algorithm SHA256).Hash.ToLowerInvariant()
        validation = 'Non-empty archive; pg_restore --list succeeded; see adjacent TOC file.'
        migration_history_note = 'Database history rows reflect migrations deployed at dump time. Migration source files remain in the repository.'
        m2_accounts_history_context = 'Captured source history at backup time; reconcile against the current reviewed migration inventory before release.'
        credentials_in_manifest = $false
    }
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestPath -Encoding utf8

    $completed = $true
    Write-Host "Backup archive: $archive"
    Write-Host "SHA-256:       $checksumPath"
    Write-Host "TOC:           $tocPath"
    Write-Host "Accounts history: $historyPath ($($historyRows.Count) rows)"
    Write-Host "All histories:    $allHistoryPath ($($tracks.Count) tracks)"
    Write-Host "Catalog counts:   $catalogPath ($($catalogRows.Count) schemas)"
    Write-Host "Security catalog: $securityPath ($($securityRows.Count) rows)"
    Write-Host "Manifest:      $manifestPath"
    Write-Warning 'Review pg_dump warnings and confirm the archive contains all required application schemas before M2 acceptance.'
}
finally {
    Restore-PgEnvironment $savedPgEnvironment
    if (-not $completed) {
        foreach ($path in @($partial, "$partial.toc.txt", "$partial.accounts-history.txt", "$partial.migration-history.tsv", "$partial.catalog.tsv", "$partial.security-catalog.tsv")) {
            if (Test-Path -LiteralPath $path) {
                Remove-Item -LiteralPath $path -Force
            }
        }
    }
}
