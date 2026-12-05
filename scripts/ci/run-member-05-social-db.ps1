param(
    [string] $Dotnet = 'dotnet',
    [string] $ResultsDirectory = (Join-Path ([IO.Path]::GetTempPath()) ("andril-social-results-" + [guid]::NewGuid().ToString('N')))
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($env:ANDRIL_M2_TEST_POSTGRES)) {
    throw 'The Member-05 acceptance gate requires ANDRIL_M2_TEST_POSTGRES for an isolated loopback PostgreSQL instance.'
}

# The Actions job creates a dedicated disposable PostgreSQL container. The
# Accounts migration references a fixed restricted role before any fixture
# databases exist. Never provision roles on a caller-supplied local server.
if ($env:GITHUB_ACTIONS -ceq 'true') {
    if ($env:GITHUB_RUN_ID -cnotmatch '^[0-9]+$' -or $env:GITHUB_RUN_ATTEMPT -cnotmatch '^[0-9]+$') {
        throw 'Unexpected disposable job identity.'
    }
    $ciContainer = "andril-social-$($env:GITHUB_RUN_ID)-$($env:GITHUB_RUN_ATTEMPT)"
    $ciSettings = [System.Data.Common.DbConnectionStringBuilder]::new()
    $ciSettings.ConnectionString = $env:ANDRIL_M2_TEST_POSTGRES
    $ciBinding = & docker port $ciContainer '5432/tcp' 2>&1
    if ($LASTEXITCODE -ne 0 -or $ciBinding -is [array] -or
        "$ciBinding" -cnotmatch '^127\.0\.0\.1:[0-9]+$' -or
        $ciSettings['Host'] -cne '127.0.0.1' -or $ciSettings['Database'] -cne 'postgres' -or
        $ciSettings['Username'] -cne 'postgres' -or "$ciBinding" -cne "127.0.0.1:$($ciSettings['Port'])") {
        throw 'Unexpected disposable PostgreSQL target.'
    }
    # LOGIN is intentionally passwordless (no password-based login is possible).
    # No membership, table privilege or elevated capability is granted here.
    "CREATE ROLE andril_accounts_runtime LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS;" |
        & docker exec -i $ciContainer psql -X -U postgres -d postgres -v ON_ERROR_STOP=1
    if ($LASTEXITCODE -ne 0) { throw 'Disposable Accounts role provisioning failed.' }
}

$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$project = Join-Path $repository 'tests/Andril.IntegrationTests/Andril.IntegrationTests.csproj'
$socialManifest = Join-Path $PSScriptRoot 'member-05-social-required-db-tests.txt'
$groupsManifest = Join-Path $PSScriptRoot 'member-05-groups-required-db-tests.txt'
$social = @(Get-Content -LiteralPath $socialManifest | Where-Object { $_ -ne '' })
$groups = @(Get-Content -LiteralPath $groupsManifest | Where-Object { $_ -ne '' })
$functionalManifest = Join-Path $PSScriptRoot 'member-05-final-functional-required-db-tests.txt'
$functional = @(Get-Content -LiteralPath $functionalManifest | Where-Object { $_ -ne '' })
$runtimeManifest = Join-Path $PSScriptRoot 'member-05-runtime-required-db-tests.txt'
$runtime = @(Get-Content -LiteralPath $runtimeManifest | Where-Object { $_ -ne '' })
$learningManifest = Join-Path $PSScriptRoot 'member-01-learning-eligibility-required-db-tests.txt'
$learning = @(Get-Content -LiteralPath $learningManifest | Where-Object { $_ -ne '' })
$cvManifest = Join-Path $PSScriptRoot 'member-01-learning-private-cv-required-db-tests.txt'
$cv = @(Get-Content -LiteralPath $cvManifest | Where-Object { $_ -ne '' })
$documentsManifest = Join-Path $PSScriptRoot 'member-01-learning-private-documents-required-db-tests.txt'
$documents = @(Get-Content -LiteralPath $documentsManifest | Where-Object { $_ -ne '' })
$ownerManifest = Join-Path $PSScriptRoot 'member-01-learning-owner-activities-required-db-tests.txt'
$owner = @(Get-Content -LiteralPath $ownerManifest | Where-Object { $_ -ne '' })
$xp = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot 'member-01-learning-xp-read-required-db-tests.txt') | Where-Object { $_ -ne '' })
$mentorship = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot 'member-01-learning-mentorship-required-db-tests.txt') | Where-Object { $_ -ne '' })
$peers = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot 'member-01-learning-peer-activities-required-db-tests.txt') | Where-Object { $_ -ne '' })
$publications = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot 'member-01-learning-publications-required-db-tests.txt') | Where-Object { $_ -ne '' })
$catalogue = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot 'member-01-learning-catalogue-required-db-tests.txt') | Where-Object { $_ -ne '' })
$lifecycle = @(Get-Content -LiteralPath (Join-Path $PSScriptRoot 'member-05-group-lifecycle-required-db-tests.txt') | Where-Object { $_ -ne '' })
$expected = $lifecycle + $social + $groups + $functional + $runtime + $learning + $cv + $documents + $owner + $xp + $mentorship + $peers + $publications + $catalogue
if ($lifecycle.Count -ne 2 -or $social.Count -ne 52 -or $groups.Count -ne 27 -or $functional.Count -ne 13 -or $runtime.Count -eq 0 -or $learning.Count -ne 15 -or $cv.Count -ne 14 -or $documents.Count -ne 9 -or $owner.Count -ne 8 -or $xp.Count -ne 7 -or $mentorship.Count -ne 2 -or $peers.Count -ne 18 -or $publications.Count -ne 9 -or $catalogue.Count -ne 15 -or @($expected | Sort-Object -Unique).Count -ne $expected.Count -or
    @($expected | Where-Object { $_ -cnotmatch '^Andril\.IntegrationTests\.Database\.[A-Za-z0-9_]+\.[A-Za-z0-9_]+$' }).Count -ne 0) {
    throw 'The Member-05 acceptance manifests are incomplete, invalid, or contain duplicates.'
}

$ResultsDirectory = [IO.Path]::GetFullPath($ResultsDirectory)
$name = 'member-05-social-db.trx'
$trx = Join-Path $ResultsDirectory $name
if (Test-Path -LiteralPath $trx) { throw 'Use a results directory without a prior Member-05 acceptance report.' }
$filter = ($expected | ForEach-Object { "FullyQualifiedName=$_" }) -join '|'
& $Dotnet test $project -c Release --filter $filter --logger "trx;LogFileName=$name" --results-directory $ResultsDirectory --verbosity minimal
$exitCode = $LASTEXITCODE
if ($exitCode -ne 0) { exit $exitCode }

[xml]$result = Get-Content -Raw -LiteralPath $trx
$observed = @($result.TestRun.Results.UnitTestResult)
$counters = $result.TestRun.ResultSummary.Counters
$mismatch = Compare-Object $expected @($observed | ForEach-Object testName) -CaseSensitive
if ($mismatch -or $observed.Count -ne $expected.Count -or [int]$counters.total -ne $expected.Count -or
    [int]$counters.executed -ne $expected.Count -or [int]$counters.passed -ne $expected.Count -or
    [int]$counters.notExecuted -ne 0 -or @($observed | Where-Object outcome -cne 'Passed').Count -ne 0) {
    $mismatch | Format-Table -AutoSize
    throw 'The Member-05 acceptance gate requires a passing result for every exact manifest entry, with zero skips.'
}
Write-Output "Verified $($social.Count) exact Social PostgreSQL tests with zero skips. Results $trx"
Write-Output "Verified $($groups.Count) exact Shared Groups PostgreSQL tests with zero skips. Results $trx"
Write-Output "Verified $($functional.Count) exact Final Functional PostgreSQL tests with zero skips. Results $trx"
Write-Output "Verified $($runtime.Count) exact Runtime Integration PostgreSQL tests with zero skips. Results $trx"

Write-Output "Verified $($lifecycle.Count) exact Group Lifecycle PostgreSQL tests with zero skips. Results $trx"
