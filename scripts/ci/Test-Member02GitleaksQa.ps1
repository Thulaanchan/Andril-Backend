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
        $script:assertionCount++
    }
    $script:assertionCount = 0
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
    Assert-Result ($approved.Count -eq 20) 'Unexpected approved inventory.'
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
    $pub06 = @($approved | Where-Object decision -CEQ 'ANDRIL-M6-M4-PUB06-2B-FINAL-INDEPENDENT-VERIFICATION-20261201')
    $expectedPub06 = @('0fca296724e42f3cfb2be04835746ac296a9acfe:contracts/flutter/learning_catalogue_v1.g.dart:generic-api-key:2')
    Assert-Result ($pub06.Count -eq 1 -and (@($pub06.fingerprint | Sort-Object) -join ([string][char]10)) -ceq (@($expectedPub06 | Sort-Object) -join ([string][char]10))) 'PUB-06 exact fingerprint inventory changed.'
    Assert-Result ($pub06[0].classification -CEQ 'false-positive' -and $pub06[0].introducingCommit -CEQ 'f8f30f25cbb2501760d51e3b2a4941b9a4b45b2b') 'PUB-06 classification or provenance binding changed.'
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
    foreach ($record in @($approved[0], $catalogue[0], $catalogue[1], $f01[0], $step54[0], $step54[1], $pub06[0])) {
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
    $allDispositions = Read-QaHistoryDispositions $manifest -RequireComplete
    $pub06Finding = @{
        Commit = $pub06[0].commit; File = $pub06[0].path; RuleID = $pub06[0].rule
        StartLine = $pub06[0].line; EndLine = $pub06[0].endLine
        StartColumn = $pub06[0].startColumn; EndColumn = $pub06[0].endColumn
        Fingerprint = $pub06[0].fingerprint
    }
    Write-TestArray @($pub06[0]) $manifest
    $pub06Dispositions = Read-QaHistoryDispositions $manifest
    Write-TestArray @($pub06Finding) $report
    $pub06Result = Get-QaGitleaksResult git 42 $report $pub06Dispositions
    Assert-Result ($pub06Result.status -ceq 'passed' -and $pub06Result.acceptedHistory -eq 1) 'Exact PUB-06 occurrence was not accepted.'
    foreach ($mismatch in @('commit','path','rule','line','span')) {
        $wrong = @{} + $pub06Finding
        switch ($mismatch) {
            'commit' { $wrong.Commit = '0123456789abcdef0123456789abcdef01234567' }
            'path' { $wrong.File = 'contracts/openapi/learning-catalogue.v1.json' }
            'rule' { $wrong.RuleID = 'different-rule' }
            'line' { $wrong.StartLine = 3; $wrong.EndLine = 3 }
            'span' { $wrong.EndColumn++ }
        }
        $wrong.Fingerprint = '{0}:{1}:{2}:{3}' -f $wrong.Commit, $wrong.File, $wrong.RuleID, $wrong.StartLine
        Write-TestArray @($wrong) $report
        $wrongResult = Get-QaGitleaksResult git 42 $report $pub06Dispositions
        Assert-Result ($wrongResult.status -ceq 'findings' -and $wrongResult.unresolvedHistory -eq 1) "Mismatched PUB-06 $mismatch was accepted."
    }
    Write-TestArray $allFindings $report
    $result = Get-QaGitleaksResult git 42 $report $allDispositions
    Assert-Result ($result.status -ceq 'passed' -and $result.acceptedHistory -eq 20 -and $result.missingDispositions -eq 0) 'Twenty exact records did not pass.'
    Write-TestArray @($allFindings[0..18]) $report
    Assert-Result ((Get-QaGitleaksResult git 42 $report $allDispositions).missingDispositions -eq 1) 'Missing expected occurrence was accepted.'
    Write-TestArray @($approved[0..18]) $manifest
    $incomplete = Read-QaHistoryDispositions $manifest
    $invalid = $false
    try { $null = Read-QaHistoryDispositions $manifest -RequireComplete } catch { $invalid = $true }
    Assert-Result $invalid 'The mandatory gate accepted an incomplete manifest.'
    Write-TestArray $allFindings $report
    Assert-Result ((Get-QaGitleaksResult git 42 $report $incomplete).unresolvedHistory -eq 1) 'Missing expected disposition was accepted.'
    foreach ($record in (@($catalogue) + @($f01) + @($step54) + @($pub06))) {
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
    $repo = Join-Path $PSScriptRoot '../..'
    $scope = Get-QaHistoryScope $repo HEAD $allDispositions
    Assert-Result ($scope.expected.Count + $scope.outside.Length -eq $allDispositions.Count) 'HEAD scope lost dispositions.'
    Assert-Result ($scope.logOptions -ceq "--full-history --diff-merges=first-parent $($scope.revision)") 'HEAD scan was not pinned.'
    $headRecords = @($allFindings | Where-Object { $scope.expected.ContainsKey($_.Fingerprint) })
    Write-TestArray $headRecords $report
    Assert-Result ((Get-QaGitleaksResult git 42 $report $scope.expected).status -ceq 'passed') 'Derived HEAD inventory was rejected.'

    # Reuse only safe metadata. Bind the F01/F04 shapes to actual fixture boundaries
    # within this checkout so these controls do not require the historical objects.
    $boundaries = @(& git -C $repo log --first-parent -3 --format=%H $scope.revision)
    Assert-Result ($LASTEXITCODE -eq 0 -and $boundaries.Count -eq 3) 'Could not establish fixture boundaries.'
    $fixtureDispositions = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    $fixtureFindings = @()
    for ($i = 0; $i -lt 2; $i++) {
        $item = @{} + $allDispositions[(@($expectedF01[0], $expectedCatalogue[0])[$i])]
        $item.commit = $boundaries[$i]
        $item.fingerprint = '{0}:{1}:{2}:{3}' -f $item.commit, $item.path, $item.rule, $item.line
        $fixtureDispositions.Add($item.fingerprint, $item)
        $fixtureFindings += @{
            Commit = $item.commit; File = $item.path; RuleID = $item.rule; StartLine = $item.line; EndLine = $item.endLine
            StartColumn = $item.startColumn; EndColumn = $item.endColumn; Fingerprint = $item.fingerprint
        }
    }
    $outsideScope = Get-QaHistoryScope $repo $boundaries[2] $fixtureDispositions
    Assert-Result ($outsideScope.expected.Count -eq 0 -and $outsideScope.outside.Length -eq 2) 'F01/F04 fixture exclusions failed.'
    Write-TestArray @() $report
    Assert-Result ((Get-QaGitleaksResult git 0 $report $outsideScope.expected).status -ceq 'passed') 'Excluded occurrences counted as missing.'
    $insideScope = Get-QaHistoryScope $repo $boundaries[0] $fixtureDispositions
    Assert-Result ($insideScope.expected.Count -eq 2 -and $insideScope.outside.Length -eq 0) 'F01/F04 fixture inclusions failed.'
    Write-TestArray $fixtureFindings $report
    Assert-Result ((Get-QaGitleaksResult git 42 $report $insideScope.expected).status -ceq 'passed') 'In-scope F01/F04 fixtures were rejected.'
    Assert-Result ((Get-QaGitleaksResult git 42 $report $outsideScope.expected).unresolvedHistory -eq 2) 'Unexpected authorized occurrences passed.'
    Write-TestArray @($fixtureFindings[0]) $report
    Assert-Result ((Get-QaGitleaksResult git 42 $report $insideScope.expected).missingDispositions -eq 1) 'Missing in-scope fixture passed.'
    foreach ($case in @(
        @{ Path = $repo; Revision = '--all' },
        @{ Path = $repo; Revision = '0000000000000000000000000000000000000000' },
        @{ Path = (Join-Path $testRoot 'missing-repository'); Revision = 'HEAD' }
    )) {
        $invalid = $false
        try { $null = Get-QaHistoryScope $case.Path $case.Revision $fixtureDispositions } catch { $invalid = $true }
        Assert-Result $invalid 'Invalid traversal or Git error was treated as exclusion.'
    }
    Write-Host "Gitleaks verifier passed $script:assertionCount assertions (existing, F01, STEP54 and traversal controls)."
} finally {
    Remove-Item -LiteralPath $report, $manifest -ErrorAction SilentlyContinue
    [IO.Directory]::Delete($testRoot)
}
