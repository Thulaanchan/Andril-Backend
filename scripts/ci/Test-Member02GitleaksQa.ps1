[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Member02GitleaksQa.ps1"

$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('andril-gitleaks-test-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($testRoot) | Out-Null
try {
    $manifest = Join-Path $testRoot 'manifest.json'
    $report = Join-Path $testRoot 'report.json'
    $approved = Read-QaJsonFile "$PSScriptRoot/member-02-gitleaks-dispositions.json"
    # Metadata-only fixtures use actual authorized identities; inventing a record
    # under either decision must now fail the exact complete-record policy.
    $entry = @{} + $approved[0]
    $commit = $entry.commit; $path = $entry.path; $rule = $entry.rule
    $fingerprint = $entry.fingerprint
    function Write-TestArray($Items, $Path) {
        ConvertTo-Json -InputObject @($Items) | Set-Content -LiteralPath $Path -Encoding utf8
    }
    function Assert-Result($Condition, [string]$Message) {
        if (!$Condition) { throw $Message }
    }
    $finding = @{
        Commit = $commit; File = $path; RuleID = $rule; StartLine = $entry.line; EndLine = $entry.endLine
        StartColumn = $entry.startColumn; EndColumn = $entry.endColumn; Fingerprint = $fingerprint; Secret = 'synthetic placeholder'
    }
    Write-TestArray @($entry) $manifest
    $dispositions = Read-QaHistoryDispositions $manifest
    Write-TestArray @($finding) $report
    $result = Get-QaGitleaksResult git 42 $report $dispositions
    Assert-Result ($result.status -ceq 'passed' -and $result.count -eq 1 -and $result.acceptedHistory -eq 1) 'Exact history match did not pass.'
    Assert-Result (!(ConvertTo-Json -InputObject $result -Depth 4).Contains($finding.Secret)) 'Scanner report emitted an unapproved field.'
    Assert-Result ((Get-QaGitleaksResult dir 42 $report $dispositions).status -ceq 'findings') 'A tracked-source finding was accepted.'
    Assert-Result ((Get-QaGitleaksResult git 2 $report $dispositions).status -ceq 'scanner or report failure') 'A scanner error was accepted.'
    Assert-Result ((Get-QaGitleaksResult git 0 $report $dispositions).status -ceq 'scanner or report failure') 'An inconsistent exit code was accepted.'
    Assert-Result ((Get-QaGitleaksResult git 42 $report $null).status -ceq 'invalid historical dispositions') 'A missing manifest was accepted.'

    $finding.EndColumn = $entry.endColumn + 1
    Write-TestArray @($finding) $report
    $result = Get-QaGitleaksResult git 42 $report $dispositions
    Assert-Result ($result.status -ceq 'findings' -and $result.unresolvedHistory -eq 1) 'A changed source span was accepted.'

    $finding.EndColumn = $entry.endColumn
    $finding.Commit = '0123456789abcdef0123456789abcdef01234567'
    $finding.Fingerprint = '{0}:{1}:{2}:{3}' -f $finding.Commit, $path, $rule, $entry.line
    Write-TestArray @($finding) $report
    Assert-Result ((Get-QaGitleaksResult git 42 $report $dispositions).unresolvedHistory -eq 1) 'A new occurrence was accepted.'

    $finding.Commit = $commit
    $finding.Fingerprint = $fingerprint
    Write-TestArray @($finding, $finding) $report
    Assert-Result ((Get-QaGitleaksResult git 42 $report $dispositions).unresolvedHistory -eq 1) 'A duplicate scan occurrence was accepted.'

    Write-TestArray @() $report
    Assert-Result ((Get-QaGitleaksResult dir 0 $report $dispositions).status -ceq 'passed') 'A valid empty tracked-source report did not pass.'
    Assert-Result ((Get-QaGitleaksResult git 0 $report $dispositions).missingDispositions -eq 1) 'A stale disposition was not detected.'
    Set-Content -LiteralPath $report -Value '{}' -Encoding utf8
    Assert-Result ((Get-QaGitleaksResult git 0 $report $dispositions).status -ceq 'scanner or report failure') 'A malformed scanner report was accepted.'
    Assert-Result ((Get-QaGitleaksResult git 0 (Join-Path $testRoot 'missing.json') $dispositions).status -ceq 'scanner or report failure') 'A missing scanner report was accepted.'

    $entry.evidence = ''
    Write-TestArray @($entry) $manifest
    $invalid = $false
    try { $null = Read-QaHistoryDispositions $manifest } catch { $invalid = $true }
    Assert-Result $invalid 'A disposition without evidence was accepted.'

    $entry.evidence = $approved[0].evidence
    Write-TestArray @($entry, $entry) $manifest
    $invalid = $false
    try { $null = Read-QaHistoryDispositions $manifest } catch { $invalid = $true }
    Assert-Result $invalid 'A duplicate disposition was accepted.'
    Assert-Result ($approved.Count -eq 19) 'Unexpected approved inventory.'
    $catalogue = @($approved | Where-Object decision -CEQ 'AND-M6-M1-M2-M3-CATALOGUE-SEC06-FULL-AUTHORIZATION-20261130')
    $expectedCatalogue = @('3238d4d28fc51eaebc9ba56443fe1d2e2abfb661:contracts/flutter/learning_catalogue_v1.g.dart:generic-api-key:2', '7acf83120a1b2bfcfc2f0e7e786c0680f6584d35:contracts/flutter/learning_catalogue_v1.g.dart:generic-api-key:2', 'f8f30f25cbb2501760d51e3b2a4941b9a4b45b2b:contracts/flutter/learning_catalogue_v1.g.dart:generic-api-key:2')
    Assert-Result ($catalogue.Count -eq 3 -and (@($catalogue.fingerprint | Sort-Object) -join "`n") -ceq (@($expectedCatalogue | Sort-Object) -join "`n")) 'Catalogue fingerprint inventory changed.'
    $f01 = @($approved | Where-Object decision -CEQ 'AND-M6-M2-CATALOGUE-F01-FINAL-EXECUTION-AUTH-20261130')
    $expectedF01 = @('078e26a4fcd3185d9e0cbbd70cbb023b85ef76d2:contracts/flutter/learning_catalogue_v1.g.dart:generic-api-key:2')
    Assert-Result ($f01.Count -eq 1 -and (@($f01.fingerprint | Sort-Object) -join "`n") -ceq (@($expectedF01 | Sort-Object) -join "`n")) 'F01 fingerprint inventory changed.'
    Assert-Result (@($approved | Where-Object { $_.fingerprint -like '078e26a4fcd3185d9e0cbbd70cbb023b85ef76d2:*' -and $_.fingerprint -cne '078e26a4fcd3185d9e0cbbd70cbb023b85ef76d2:contracts/flutter/learning_catalogue_v1.g.dart:generic-api-key:2' }).Count -eq 0) 'Unknown F01 occurrence.'
    Assert-Result (@($approved | Where-Object decision -CEQ 'AND-M5-M2-M6-FIX03-FINAL-AUTH-20261128').Count -eq 11) 'FIX03 inventory changed.'
    $step54 = @($approved | Where-Object decision -CEQ 'AND-M6-M2-M5-STEP54-EXACT-HISTORICAL-DISPOSITION-20261201')
    $expectedStep54 = @(
        '9e66a1876e100c5d0c96544ec247401aea29f75e:contracts/flutter/learning_catalogue_v1.g.dart:generic-api-key:2',
        '07bd7c48bd2753b16460696a1505eea0a0bd1a4f:tests/Andril.SecurityTests/Groups/GroupMembershipControllerTests.cs:generic-api-key:487'
    )
    Assert-Result ($step54.Count -eq 2 -and (@($step54.fingerprint | Sort-Object) -join "`n") -ceq (@($expectedStep54 | Sort-Object) -join "`n")) 'STEP54 exact fingerprint inventory changed.'
    Assert-Result ((@($step54 | Where-Object classification -CEQ 'false-positive')).Count -eq 1 -and (@($step54 | Where-Object classification -CEQ 'synthetic-fixture')).Count -eq 1) 'STEP54 classifications changed.'
    foreach ($record in $step54) {
        $single = @{} + $record
        Write-TestArray @($single) $manifest
        $singleApproved = Read-QaHistoryDispositions $manifest
        $singleFinding = @{ Commit = $record.commit; File = $record.path; RuleID = $record.rule
            StartLine = $record.line; EndLine = $record.endLine; StartColumn = $record.startColumn
            EndColumn = $record.endColumn; Fingerprint = $record.fingerprint }
        Write-TestArray @($singleFinding) $report
        Assert-Result ((Get-QaGitleaksResult git 42 $report $singleApproved).status -ceq 'passed') 'Authorized STEP54 finding did not pass.'
        $singleFinding.EndColumn++
        Write-TestArray @($singleFinding) $report
        Assert-Result ((Get-QaGitleaksResult git 42 $report $singleApproved).status -ceq 'findings') 'Changed STEP54 source span was accepted.'
        $singleFinding.EndColumn = $record.endColumn
        Write-TestArray @($singleFinding, $singleFinding) $report
        Assert-Result ((Get-QaGitleaksResult git 42 $report $singleApproved).status -ceq 'findings') 'Duplicate STEP54 finding was accepted.'
    }
    foreach ($record in @($approved[0], $catalogue[0], $catalogue[1], $f01[0], $step54[0], $step54[1])) {
        foreach ($field in @('commit', 'introducingCommit', 'rule', 'path', 'line', 'endLine', 'startColumn', 'endColumn', 'fingerprint', 'classification', 'evidence', 'decision')) {
            $changed = @{} + $record
            if ($field -in @('line', 'endLine', 'startColumn', 'endColumn')) { $changed[$field]++ }
            else { $changed[$field] += '-unapproved' }
            Write-TestArray @($changed) $manifest
            $invalid = $false
            try { $null = Read-QaHistoryDispositions $manifest } catch { $invalid = $true }
            Assert-Result $invalid "Changed $field authorization was accepted."
        }
    }
    $allFindings = @($approved | ForEach-Object {
        @{ Commit = $_.commit; File = $_.path; RuleID = $_.rule; StartLine = $_.line; EndLine = $_.endLine
           StartColumn = $_.startColumn; EndColumn = $_.endColumn; Fingerprint = $_.fingerprint }
    })
    Write-TestArray $approved $manifest
    $allDispositions = Read-QaHistoryDispositions $manifest
    Write-TestArray $allFindings $report
    $result = Get-QaGitleaksResult git 42 $report $allDispositions
    Assert-Result ($result.status -ceq 'passed' -and $result.acceptedHistory -eq 19 -and $result.missingDispositions -eq 0) 'Nineteen exact records did not pass.'
    Write-TestArray @($allFindings[0..17]) $report
    Assert-Result ((Get-QaGitleaksResult git 42 $report $allDispositions).missingDispositions -eq 1) 'Missing expected occurrence was accepted.'
    Write-TestArray @($approved[0..17]) $manifest
    $incomplete = Read-QaHistoryDispositions $manifest
    Write-TestArray $allFindings $report
    Assert-Result ((Get-QaGitleaksResult git 42 $report $incomplete).unresolvedHistory -eq 1) 'Missing expected disposition was accepted.'
    foreach ($record in (@($catalogue) + @($f01) + @($step54))) {
        $unknown = @{} + $record
        $unknown.commit = '0123456789abcdef0123456789abcdef01234567'
        $unknown.introducingCommit = $unknown.commit
        $unknown.fingerprint = '{0}:{1}:{2}:{3}' -f $unknown.commit, $unknown.path, $unknown.rule, $unknown.line
        foreach ($decision in @($record.decision, 'AND-M5-M2-M6-FIX03-FINAL-AUTH-20261128', 'unapproved-decision')) {
            $unknown.decision = $decision
            Write-TestArray @($unknown) $manifest
            $invalid = $false
            try { $null = Read-QaHistoryDispositions $manifest } catch { $invalid = $true }
            Assert-Result $invalid 'An additional fingerprint or unauthorized decision was accepted.'
        }
    }
    Write-Host 'Gitleaks disposition verifier tests passed (existing cases plus exact nineteen-record authorization and Catalogue fingerprint controls).'
} finally {
    Remove-Item -LiteralPath $report, $manifest -ErrorAction SilentlyContinue
    [IO.Directory]::Delete($testRoot)
}
